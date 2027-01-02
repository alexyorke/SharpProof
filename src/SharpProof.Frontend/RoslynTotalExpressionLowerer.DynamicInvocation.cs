namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // Opaque-boundary names for every runtime-binder site funnelled through
    // DynamicBinding, plus the function-pointer dispatch that shares its loop.
    private const string DynamicDispatchBoundary = "dynamic-dispatch";
    private const string DynamicConstructionBoundary = "dynamic-construction";
    private const string DynamicGetBoundary = "dynamic-get";
    private const string DynamicSetBoundary = "dynamic-set";
    private const string DynamicIndexGetBoundary = "dynamic-index-get";
    private const string DynamicIndexSetBoundary = "dynamic-index-set";
    private const string DynamicUnaryBoundary = "dynamic-unary";
    private const string DynamicBinaryBoundary = "dynamic-binary";
    private const string DynamicTruthBoundary = "dynamic-truth";
    private const string DynamicConversionBoundary = "dynamic-conversion";
    private const string FunctionPointerDispatchBoundary = "function-pointer-dispatch";

    private TotalBodyValue? LowerDynamicInvocation(IDynamicInvocationOperation invocation, IrBlockId block, int depth)
    {
        if (invocation.Language != LanguageNames.CSharp || invocation.Type?.TypeKind != TypeKind.Dynamic)
        { return null; }

        IOperation? receiver = invocation.Operation;
        if (receiver is IDynamicMemberReferenceOperation member)
        {
            receiver = member.Instance;
            if (receiver?.Type?.TypeKind != TypeKind.Dynamic &&
                ((receiver?.Type ?? member.ContainingType) is not INamedTypeSymbol owner ||
                    receiver != null && !owner.IsReferenceType ||
                    !CanDispatchStaticallyNamedGroup(owner, member.MemberName, receiver == null,
                        includeStatic: receiver is IInstanceReferenceOperation { IsImplicit: true })))
            { return null; }
        }
        else if (receiver.Type?.TypeKind != TypeKind.Dynamic &&
            (receiver.Type is not INamedTypeSymbol { DelegateInvokeMethod: { IsVararg: false } invoke } delegateType ||
                invoke.ReturnType.IsRefLikeType || !invoke.ReturnsVoid && !IsAdmittedCallType(invoke.ReturnType) ||
                invoke.Parameters.Any(static p => p.RefKind.IsReadOnlyParameter() || p.Type.IsRefLikeType || !IsAdmittedCallType(p.Type)) ||
                !CanBindDynamically(delegateType, [invoke], MethodKind.DelegateInvoke)))
        { return null; }

        // DynamicBinding validates each argument in evaluation order and exposes ref/out storage on both exits.
        return DynamicBinding(invocation, receiver, invocation.Arguments, null, block, depth, DynamicDispatchBoundary);
    }

    private TotalBodyValue? LowerDynamicConstruction(IDynamicObjectCreationOperation creation, IrBlockId block, int depth)
    {
        if (creation is not { Type: INamedTypeSymbol { IsAbstract: false } owner } ||
            creation.Language != LanguageNames.CSharp ||
            creation.Initializer != null && InRootConstructionInitializer?.Invoke() != true ||
            !CanBindDynamically(owner, owner.InstanceConstructors, MethodKind.Constructor))
        { return null; }
        var constructed = DynamicBinding(creation, null, creation.Arguments, null, block, depth, DynamicConstructionBoundary);
        // The CFG emits initializer operations separately after capturing the
        // result. Direct member initializers retain them on the creation.
        return creation.Initializer is { } initializer && constructed is { Classification.IsExact: true } value
            ? LowerObjectInitializer(initializer, value.Value, value.Continuation, depth)
            : constructed;
    }

    private TotalBodyValue? DynamicAccess(IOperation operation, IrBlockId block, int depth)
    {
        var store = operation as ISimpleAssignmentOperation;
        if (store?.IsRef == true)
        { return null; }
        return (store?.Target ?? operation) switch
        {
            IDynamicMemberReferenceOperation { Instance: { Type.TypeKind: TypeKind.Dynamic } receiver, TypeArguments.IsEmpty: true } =>
                DynamicBinding(operation, receiver, [], store?.Value, block, depth, store == null ? DynamicGetBoundary : DynamicSetBoundary),
            IDynamicIndexerAccessOperation { Operation: { Type.TypeKind: TypeKind.Dynamic } receiver } indexer =>
                DynamicBinding(operation, receiver, indexer.Arguments, store?.Value, block, depth, store == null ? DynamicIndexGetBoundary : DynamicIndexSetBoundary),
            _ => null
        };
    }

    // Shared tail for every site where the Microsoft.CSharp runtime binder
    // may run user code (dotnet/runtime v10.0.0, RuntimeBinder/Binder.cs):
    // InvokeMember:160 / Invoke:131 (dynamic-dispatch), InvokeConstructor:199
    // (dynamic-construction), GetMember:110 / SetMember:259 (dynamic-get/set),
    // GetIndex:90 / SetIndex:237 (dynamic-index-get/set), UnaryOperation:282
    // (dynamic-unary), BinaryOperation:33 (dynamic-binary), Convert:62
    // (dynamic-conversion, and the bool conversion behind dynamic-truth).
    // An explicit result type preserves the former single-operand dynamic
    // truth/conversion tail: no compilation requirement and no pin, as no
    // later input can overwrite the sole argument. Defaults preserve the
    // compilation gate, pinning, object/construction result and the
    // operation-based dynamic ref-kind source of all other callers; the
    // resolver/validator hooks let the function-pointer dispatch (whose
    // ref-kinds come from its signature and whose explicit-argument check
    // aborts mid-loop) share this loop without changing its gates.
    private TotalBodyValue? DynamicBinding(IOperation operation, IOperation? receiver, ImmutableArray<IOperation> arguments,
        IOperation? assigned, IrBlockId block, int depth, string boundary, ITypeSymbol? explicitResultType = null,
        bool pinArguments = true, Func<int, RefKind?>? argumentRefKind = null,
        Func<int, bool>? argumentValidator = null)
    {
        var compilation = _context.Compilation;
        if (explicitResultType == null && compilation == null)
        { return null; }
        // Each subsequent argument and the right hand side can overwrite earlier inputs.
        var inputs = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length + (receiver == null ? 0 : 1) + (assigned == null ? 0 : 1));
        if (receiver != null)
        {
            if (LowerAwaitedExactValue(operation, receiver, block, depth, out var instance) is { } approximate)
            { return approximate; }
            block = instance.Continuation;
            inputs.Add(Pin(receiver, instance.Value, block));
        }
        List<IrVarId>? outputs = null;
        for (var index = 0; index < arguments.Length + (assigned == null ? 0 : 1); index++)
        {
            if (argumentValidator != null && !argumentValidator(index))
            { return null; }
            var argument = index < arguments.Length ? arguments[index] : assigned!;
            if ((argumentRefKind?.Invoke(index) ?? TotalLoweringContext.DynamicArgumentRefKind(operation, index)) is { } kind && kind != RefKind.None)
            {
                if (kind is not (RefKind.Ref or RefKind.Out) ||
                    LowerDynamicReferenceArgument(argument, kind, block, depth + 1, outputs ??= []) is not { } reference)
                { return null; }
                if (!reference.Classification.IsExact)
                { return Approximate(operation, reference.Continuation, reference.Classification.Abstention); }
                block = reference.Continuation;
                inputs.Add(reference.Value);
                continue;
            }
            if (LowerAwaitedExactValue(operation, argument, block, depth, out var value) is { } approximate)
            { return approximate; }
            block = value.Continuation;
            inputs.Add(pinArguments ? Pin(argument, value.Value, block) : value.Value);
        }
        var resultType = operation is IDynamicObjectCreationOperation ? operation.Type : explicitResultType ?? compilation!.ObjectType;
        return EmitUnknownRuntimeCall(operation, inputs.MoveToImmutable(),
            resultType?.SpecialType == SpecialType.System_Void ? null : resultType, block, boundary,
            outputs == null ? default : ToExposedOutputs(outputs));
    }

    private TotalBodyValue? LowerDynamicReferenceArgument(IOperation argument, RefKind kind, IrBlockId block, int depth,
        List<IrVarId> outputs)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = UnwrapFrameworkRefArgument(argument);
        if (!IsAdmittedCallType(operand.Type) || operand.Type!.IsRefLikeType || RootBody?.Invoke() != true)
        { return null; }
        var type = _context.Type(operand.Type);
        var placeholder = CSharpOperationSemantics.DefaultValue(_factory, type);
        if (operand is IDiscardOperation)
        { return kind == RefKind.Out ? new(placeholder, block, FrontendSubsetClassification.Exact) : null; }

        var address = operand is IFlowCaptureReferenceOperation capture && _context.IsDynamicReferenceCapture(capture.Id) &&
            (_context.CapturedArrayElement(operand) != null || _context.CapturedField(operand) != null)
            ? new TotalBodyValue(placeholder, block, FrontendSubsetClassification.Exact)
            : LowerDynamicHeapAddress(operand, block, depth);
        if (address is { } heap)
        {
            if (!heap.Classification.IsExact)
            { return heap; }
            block = heap.Continuation;
            // The opaque call invalidates heap storage. The address is evaluated now,
            // but a later argument can change the value held at that address.
            if (kind == RefKind.Out)
            { return new(placeholder, block, FrontendSubsetClassification.Exact); }
            var input = _context.Temporary(type);
            _builder!.Havoc(block, _context.Site(operand), IrHavocKind.Variables, IrHavocOrigin.Approximation, input);
            return new(_factory.Variable(input), block, FrontendSubsetClassification.Exact);
        }

        var symbol = operand switch
        {
            ILocalReferenceOperation local => (ISymbol)local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFlowCaptureReferenceOperation storageCapture when _context.IsDynamicReferenceCapture(storageCapture.Id) =>
                _context.StorageCaptureSymbol(storageCapture.Id),
            _ => null
        };
        if (symbol is not (ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol) ||
            symbol is IParameterSymbol { RefKind: not RefKind.None } caller && !_context.IsWritableRootReference(caller) ||
            !CanUseSymbolStorage(symbol) || !SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, _context.Target))
        { return null; }
        var captured = _context.OwnerCapturedStorage(Spend, Calls);
        if (captured.IsDefault || captured.Contains(symbol, SymbolEqualityComparer.Default) || _context.HasForgottenCell(symbol))
        { return null; }
        var storage = _context.Variable(symbol);
        if (!outputs.Contains(storage))
        { outputs.Add(storage); }
        // A ref argument supplies a location, so its current value is read by the
        // call after later arguments have run. An out argument never reads it.
        return new(kind == RefKind.Out ? placeholder : _factory.Variable(storage), block, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue? LowerDynamicHeapAddress(IOperation operand, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var root = CSharpOperationSemantics.StructFieldChainRoot(operand);
        var isHeapRoot = root is IArrayElementReferenceOperation element && CSharpOperationSemantics.IsModeledElementAccess(element) ||
            root is IFieldReferenceOperation { Field: { IsStatic: true } or { ContainingType.IsReferenceType: true } };
        if (isHeapRoot && (operand is IArrayElementReferenceOperation ||
                operand is IFieldReferenceOperation { Field: { IsVolatile: false, RefKind: RefKind.None } } field &&
                    CanLowerFrameworkFieldRef(field, RefKind.Ref, isRoot: true, nesting: 0)))
        {
            return HeapArgumentAddress(operand, block, depth) ??
                new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
        }
        return null;
    }

    private bool CanDispatchStaticallyNamedGroup(INamedTypeSymbol owner, string name, bool isStatic, bool includeStatic = false)
    {
        if (owner.TypeKind == TypeKind.Interface && isStatic)
        { return false; }
        var types = owner.TypeKind == TypeKind.Interface ? owner.AllInterfaces.ToList() : new List<INamedTypeSymbol>();
        for (var type = owner; type != null; type = type.BaseType)
        { types.Add(type); }
        var candidates = types.SelectMany(type => type.GetMembers(name))
            .Where(member => isStatic ? member.IsStatic : includeStatic || !member.IsStatic).ToArray();
        return CanBindDynamically(owner, candidates, MethodKind.Ordinary);
    }

    private bool CanBindDynamically(INamedTypeSymbol owner, IReadOnlyCollection<ISymbol> candidates, MethodKind kind)
    {
        return !owner.IsComImport && !owner.IsRefLikeType && IsAdmittedCallType(owner) &&
            candidates.Count > 0 && candidates.All(candidate =>
                candidate is IMethodSymbol { RefKind: RefKind.None } method && method.MethodKind == kind &&
                !IsSharpProofApi(method.ContainingNamespace) &&
                (method.DeclaringSyntaxReferences.IsEmpty
                    ? MetadataCallee?.Invoke(method) == null
                    : HasNoPreconditions?.Invoke(method, _context) == true));
    }
}
