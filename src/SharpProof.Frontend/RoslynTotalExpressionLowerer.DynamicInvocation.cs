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
        if (invocation.Type?.TypeKind != TypeKind.Dynamic ||
            invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax ||
            syntax.ArgumentList.Arguments.Count != invocation.Arguments.Length)
        { return null; }

        IOperation? receiver;
        if (invocation.Operation is IDynamicMemberReferenceOperation member)
        {
            receiver = member.Instance;
            if (receiver?.Type?.TypeKind != TypeKind.Dynamic)
            {
                if ((receiver?.Type ?? member.ContainingType) is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface, IsComImport: false } owner ||
                    !CanDispatchStaticallyNamedGroup(owner, member.MemberName, receiver == null))
                { return null; }
            }
        }
        else if (invocation.Operation.Type?.TypeKind == TypeKind.Dynamic)
        { receiver = invocation.Operation; }
        else if (invocation.Operation.Type is INamedTypeSymbol
            {
                TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { RefKind: RefKind.None, IsVararg: false } invoke
            } && !invoke.ReturnType.IsRefLikeType && (invoke.ReturnsVoid || IsAdmittedCallType(invoke.ReturnType)) &&
            invoke.Parameters.All(static parameter =>
                parameter.RefKind == RefKind.None && !parameter.Type.IsRefLikeType && IsAdmittedCallType(parameter.Type)) &&
            syntax.ArgumentList.Arguments.All(static argument => argument.RefKindKeyword.RawKind == 0) &&
            CanBindDynamically(invoke))
        { receiver = invocation.Operation; }
        else
        { return null; }

        return DynamicBinding(invocation, receiver, invocation.Arguments, null, block, depth, DynamicDispatchBoundary);
    }

    private TotalBodyValue? LowerDynamicConstruction(IDynamicObjectCreationOperation creation, IrBlockId block, int depth)
    {
        if (creation is not { Type: INamedTypeSymbol { TypeKind: TypeKind.Class, IsComImport: false, IsAbstract: false } owner } ||
            creation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax { ArgumentList: { } arguments } ||
            creation.Initializer != null && InRootConstructionInitializer?.Invoke() != true ||
            arguments.Arguments.Count != creation.Arguments.Length ||
            owner.InstanceConstructors.IsEmpty || owner.InstanceConstructors.Any(constructor => !CanBindDynamically(constructor)))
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
            var instance = LowerBodyValue(receiver, block, depth + 1);
            if (!instance.Classification.IsExact)
            { return Approximate(operation, instance.Continuation, instance.Classification.Abstention); }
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
            var value = LowerBodyValue(argument, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            inputs.Add(pinArguments ? Pin(argument, value.Value, block) : value.Value);
        }
        var resultType = operation is IDynamicObjectCreationOperation ? operation.Type : explicitResultType ?? compilation!.ObjectType;
        return EmitUnknownRuntimeCall(operation, inputs.MoveToImmutable(), resultType, block, boundary,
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
        if (operand is IArrayElementReferenceOperation element && CSharpOperationSemantics.IsModeledElementAccess(element) ||
            operand is IFieldReferenceOperation { Field: { IsVolatile: false, RefKind: RefKind.None, ContainingType.IsReferenceType: true } } field &&
                CanLowerFrameworkFieldRef(field, RefKind.Ref, _context.Compilation, isRoot: true, nesting: 0))
        {
            return HeapArgumentAddress(operand, block, depth) ??
                new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
        }
        return null;
    }

    private bool CanBindDynamically(IMethodSymbol method) =>
        !IsSharpProofApi(method.ContainingNamespace) &&
        (method.DeclaringSyntaxReferences.IsEmpty
            ? MetadataCallee?.Invoke(method) == null
            : HasNoPreconditions?.Invoke(method, _context) == true);

    private bool CanDispatchStaticallyNamedGroup(INamedTypeSymbol owner, string name, bool isStatic)
    {
        var found = false;
        // Interface inheritance has no BaseType chain. Check every inherited overload
        // before allowing the runtime binder to select an instance method.
        if (owner.TypeKind == TypeKind.Interface && (isStatic || !owner.AllInterfaces.All(CheckMembers)))
        { return false; }
        for (var type = owner; type != null; type = type.BaseType)
        {
            if (!CheckMembers(type))
            { return false; }
        }
        return found;

        bool CheckMembers(INamedTypeSymbol type)
        {
            foreach (var candidate in type.GetMembers(name))
            {
                if (candidate.IsStatic != isStatic)
                { continue; }
                if (candidate is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly || !CanBindDynamically(method))
                { return false; }
                found = true;
            }
            return true;
        }
    }
}
