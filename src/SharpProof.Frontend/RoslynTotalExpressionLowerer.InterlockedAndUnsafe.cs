namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private const int MaximumFrameworkRefNestingDepth = 32;

    private TotalBodyValue? InterlockedOrUnsafeBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        var returnsByRef = ReturnsByRefOrReadonly(method);
        if (!returnsByRef && !method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            returnsByRef && !IsValueUse(invocation))
        { return null; }
        return LowerMetadataRefCall(invocation, block, depth, escapeAddresses: false);
    }

    private TotalBodyValue? InterlockedOrUnsafeRefReturn(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!ReturnsByRefOrReadonly(invocation.TargetMethod))
        { return null; }
        var lowered = LowerMetadataRefCall(invocation, block, depth, escapeAddresses: true);
        return lowered is { Classification.IsExact: true } exact
            ? new(_factory.Boolean(true), exact.Continuation, FrontendSubsetClassification.Exact)
            : lowered;
    }

    private TotalBodyValue? UnsafeRefMutation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false, Target: IInvocationOperation assigned } => assigned,
            IIncrementOrDecrementOperation { Target: IInvocationOperation incremented } => incremented,
            ICompoundAssignmentOperation { Target: IInvocationOperation compounded } => compounded,
            _ => null
        };
        if (target == null || !target.TargetMethod.ReturnsByRef || target.TargetMethod.ReturnsByRefReadonly ||
            !IsAdmittedCallType(operation.Type))
        { return null; }
        var exposed = new List<IrVarId>();
        if (LowerMetadataRefCall(target, block, depth + 1, escapeAddresses: false, exposed) is not { } old)
        { return null; }
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        var outputs = ToExposedOutputs(exposed);
        if (operation is ISimpleAssignmentOperation store)
        {
            var right = LowerBodyValue(store.Value, old.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(store, right.Continuation, right.Classification.Abstention); }
            return new(right.Value, EmitUnsafeRefWrite(store, target.TargetMethod, right.Value, right.Continuation, outputs),
                FrontendSubsetClassification.Exact);
        }
        var next = UpdateValue(operation, old.Value, old.Continuation, depth);
        return next.Classification.IsExact
            ? MutationResult(operation, old.Value, next.Value,
                EmitUnsafeRefWrite(operation, target.TargetMethod, next.Value, next.Continuation, outputs))
            : next;
    }

    private TotalBodyValue? LowerMetadataRefCall(IInvocationOperation invocation, IrBlockId block, int depth,
        bool escapeAddresses, List<IrVarId>? exposed = null)
    {
        if (!AllowOpaqueCalls || ShadowCallSkeleton || InConstructionInitializer?.Invoke() == true)
        { return null; }
        return CanLowerFrameworkRefCall(invocation, RootBody?.Invoke() != false, nesting: 0)
            ? LowerFrameworkRefCall(invocation, block, depth, exposed ?? [], [], escapeAddresses)
            : null;
    }

    private static bool IsAdmittedCallType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsValueDomainOrDynamic(type);
    }

    private bool CanLowerFrameworkRefCall(IInvocationOperation invocation, bool isRoot, int nesting)
    {
        if (nesting >= MaximumFrameworkRefNestingDepth)
        { return false; }
        var method = invocation.TargetMethod;
        if (method.MethodKind != MethodKind.Ordinary || method.IsVararg ||
            !method.DeclaringSyntaxReferences.IsEmpty ||
            method.IsStatic != (invocation.Instance == null) ||
            !method.ReturnsVoid && !IsAdmittedCallType(method.ReturnType) ||
            IsSharpProofApi(method.ContainingNamespace) ||
            MetadataCallee?.Invoke(method) != null)
        { return false; }
        if (invocation.Instance is { } instance &&
            instance.Type is not { IsReferenceType: true } &&
            !(instance.Type is { TypeKind: TypeKind.Struct } &&
                CanLowerFrameworkRefArgument(instance, method.IsReadOnly ? RefKind.In : RefKind.Ref, isRoot, nesting + 1)))
        { return false; }
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) ||
                !IsAdmittedCallType(parameter.Type))
            { return false; }
            if (parameter.RefKind != RefKind.None &&
                !CanLowerFrameworkRefArgument(argument.Value, parameter.RefKind, isRoot, nesting))
            { return false; }
        }
        return true;
    }

    private bool CanLowerFrameworkRefArgument(IOperation value, RefKind refKind, bool isRoot, int nesting)
    {
        if (nesting >= MaximumFrameworkRefNestingDepth)
        { return false; }
        value = UnwrapFrameworkRefArgument(value);
        if (value is IFlowCaptureReferenceOperation capture)
        {
            if (_context.ResolvedCapturedStore(value) is { } resolved)
            { value = resolved; }
            else if (_context.StorageCaptureSymbol(capture.Id) is { } capturedSymbol)
            { return CanUseSymbolStorage(capturedSymbol); }
        }
        if (value is IDiscardOperation)
        { return refKind == RefKind.Out; }
        if (value is ILocalReferenceOperation { Local.HasConstantValue: false } or IParameterReferenceOperation)
        { return TryReferenceArgumentStorage(value, out _); }
        if (PointerAccessOperands(value) is { } pointerChildren &&
            CSharpOperationSemantics.IsDataPointerType(pointerChildren[0].Type))
        { return true; }
        if (value is IFieldReferenceOperation fieldRef)
        { return CanLowerFrameworkFieldRef(fieldRef, refKind, isRoot, nesting); }
        if (value is IArrayElementReferenceOperation element)
        { return isRoot && CSharpOperationSemantics.IsFrameworkElementAccess(element); }
        if (value is IPropertyReferenceOperation property && IsAdmittedSpanElement(property))
        { return isRoot; }
        if (value is IInvocationOperation nested && ReturnsByRefOrReadonly(nested.TargetMethod))
        { return CanLowerFrameworkRefCall(nested, isRoot, nesting + 1); }
        return refKind.IsReadOnlyParameter() && IsAdmittedCallType(value.Type);
    }

    private bool CanUseSymbolStorage(ISymbol symbol)
    {
        if (RootClosure != null && RootClosure.Captures.Contains(symbol, SymbolEqualityComparer.Default))
        { return false; }
        return symbol switch
        {
            IParameterSymbol parameter => _context.HasParameterStorage(parameter),
            ILocalSymbol local => local.RefKind == RefKind.None && !local.HasConstantValue,
            _ => false
        };
    }

    private bool CanLowerFrameworkFieldRef(IFieldReferenceOperation fieldRef, RefKind refKind,
        bool isRoot, int nesting)
    {
        var field = fieldRef.Field;
        var isRefField = field.RefKind != RefKind.None;
        if (!isRoot || field.IsConst || field.IsFixedSizeBuffer || !IsAdmittedCallType(field.Type) ||
            isRefField && (field.IsStatic || !field.ContainingType.IsRefLikeType ||
                field.RefKind == RefKind.RefReadOnly && !refKind.IsReadOnlyParameter()))
        { return false; }
        if (field.IsStatic)
        {
            if (fieldRef.Instance != null || CSharpOperationSemantics.HasThreadStaticAttribute(field))
            { return false; }
            if (field.IsReadOnly && !refKind.IsReadOnlyParameter() &&
                !(_context.Target.MethodKind == MethodKind.StaticConstructor && IsInitializedOwnType(field.ContainingType)))
            { return false; }
            return field.ContainingType.StaticConstructors.Length == 0 ||
                TypeInitializationFree?.Invoke(field.ContainingType) == true ||
                IsInitializedOwnType(field.ContainingType);
        }
        var implicitThis = IsImplicitThis(fieldRef.Instance) ||
            fieldRef.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            !_context.Target.IsStatic && field.ContainingType.TypeKind == TypeKind.Struct;
        if (field.IsReadOnly && !refKind.IsReadOnlyParameter() &&
            !((_context.Target.MethodKind == MethodKind.Constructor || _context.Target.IsInitOnly) && implicitThis &&
                SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType.OriginalDefinition, field.ContainingType.OriginalDefinition)))
        { return false; }
        if (implicitThis)
        { return true; }
        if (fieldRef.Instance == null)
        { return false; }
        if (field.ContainingType.IsReferenceType)
        { return true; }
        return field.ContainingType.TypeKind == TypeKind.Struct &&
            CanLowerFrameworkRefArgument(fieldRef.Instance, refKind, isRoot, nesting + 1);
    }

    private static IOperation UnwrapFrameworkRefArgument(IOperation value)
    {
        while (true)
        {
            if (value is IDeclarationExpressionOperation { Expression: { } declared })
            { value = declared; continue; }
            if (value is IParenthesizedOperation parenthesized)
            { value = parenthesized.Operand; continue; }
            return value;
        }
    }

    private static ImmutableArray<(int Ordinal, IrVarId? Local)> ToExposedOutputs(List<IrVarId> locals)
    {
        if (locals.Count == 0)
        { return []; }
        var builder = ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>(locals.Count);
        for (var index = 0; index < locals.Count; index++)
        { builder.Add((-1, locals[index])); }
        return builder.MoveToImmutable();
    }

    private TotalBodyValue LowerFrameworkRefCall(IInvocationOperation invocation, IrBlockId block, int depth,
        List<IrVarId> parentExposed, HashSet<IrVarId> parentSeen, bool escapeAddresses)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        escapeAddresses |= CSharpOperationSemantics.IsPointerType(method.ReturnType) ||
            TotalSourceCallSession.MayBeRefLike(method.ReturnType) ||
            method.Parameters.Any(static parameter => parameter.RefKind is RefKind.Ref or RefKind.Out &&
                (CSharpOperationSemantics.IsPointerType(parameter.Type) || TotalSourceCallSession.MayBeRefLike(parameter.Type)));
        var callExposed = new List<IrVarId>();
        var callSeen = new HashSet<IrVarId>();
        IrTerm? receiver = null;
        if (invocation.Instance is { } instance)
        {
            var loweredInstance = instance.Type!.IsReferenceType
                ? (IsImplicitThis(instance) ? new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact)
                    : LowerBodyValue(instance, block, depth + 1))
                : LowerFrameworkRefArgument(instance, null, block, depth + 1, callExposed, callSeen, escapeAddresses);
            if (!loweredInstance.Classification.IsExact)
            { return Approximate(invocation, loweredInstance.Continuation, loweredInstance.Classification.Abstention); }
            if (instance.Type.IsReferenceType && !IsImplicitThis(instance))
            { receiver = Pin(instance, loweredInstance.Value, loweredInstance.Continuation); }
            block = loweredInstance.Continuation;
        }
        var arguments = invocation.Arguments;
        var values = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length);
        values.Count = arguments.Length;
        var ordered = OrderOpaqueArguments(arguments);
        for (var step = 0; step < arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = arguments[index];
            var parameter = argument.Parameter!;
            var lowered = parameter.RefKind == RefKind.None
                ? TryLowerReferenceArrayArgument(argument, block, depth + 1)
                    ?? LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1)
                : LowerFrameworkRefArgument(argument.Value, parameter, block, depth + 1, callExposed, callSeen, escapeAddresses);
            if (!lowered.Classification.IsExact)
            { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
            values[index] = parameter.RefKind == RefKind.None
                ? Pin(argument.Value, lowered.Value, lowered.Continuation)
                : lowered.Value;
            block = lowered.Continuation;
        }
        if (receiver != null)
        { block = CheckReceiver(invocation, receiver, block); }
        for (var index = 0; index < callExposed.Count; index++)
        {
            var variable = callExposed[index];
            if (parentSeen.Add(variable))
            { parentExposed.Add(variable); }
        }
        return EmitOpaqueCall(invocation, method, values.MoveToImmutable(), block, null, IrOpaqueCallEffects.All,
            exposedOutputs: ToExposedOutputs(callExposed));
    }

    private TotalBodyValue LowerFrameworkRefArgument(IOperation rawValue, IParameterSymbol? parameter, IrBlockId block, int depth,
        List<IrVarId> exposed, HashSet<IrVarId> seenLocals, bool escapeAddresses)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = UnwrapFrameworkRefArgument(rawValue);
        escapeAddresses &= parameter == null || MayRetainReference(parameter);
        var defaultTerm = parameter != null
            ? CSharpOperationSemantics.DefaultValue(_factory, _context.Type(parameter.Type))
            : _factory.Boolean(false);
        var isOut = parameter?.RefKind == RefKind.Out;
        ISymbol? storageSymbol = null;
        IrVarId storage = default;
        if (value is IFlowCaptureReferenceOperation capture)
        {
            if (_context.ResolvedCapturedStore(value) is { } resolved)
            { value = resolved; }
            else if (_context.StorageCaptureSymbol(capture.Id) is { } capturedSymbol)
            {
                storageSymbol = capturedSymbol;
                storage = _context.Variable(capturedSymbol);
            }
        }
        if (storageSymbol == null &&
            value is ILocalReferenceOperation { Local.HasConstantValue: false } or IParameterReferenceOperation)
        {
            _ = TryReferenceArgumentStorage(value, out storage);
            storageSymbol = value is ILocalReferenceOperation local ? local.Local
                : ((IParameterReferenceOperation)value).Parameter;
        }
        if (storageSymbol != null)
        {
            if (seenLocals.Add(storage))
            { exposed.Add(storage); }
            if (escapeAddresses)
            { _context.MarkEscapedAddress(storageSymbol); }
            return new(isOut ? defaultTerm : _factory.Variable(storage),
                block, FrontendSubsetClassification.Exact);
        }
        if (value is IDiscardOperation)
        { return new(defaultTerm, block, FrontendSubsetClassification.Exact); }
        if (value is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            !_context.Target.IsStatic && _context.Target.ContainingType.TypeKind == TypeKind.Struct &&
            _context.Receiver is { } selfReceiver)
        {
            if (seenLocals.Add(selfReceiver.Current))
            { exposed.Add(selfReceiver.Current); }
            return new(isOut ? defaultTerm : _factory.Variable(selfReceiver.Current),
                block, FrontendSubsetClassification.Exact);
        }
        if (PointerAccessOperands(value) is { } pointerChildren &&
            CSharpOperationSemantics.IsDataPointerType(pointerChildren[0].Type))
        {
            var address = LowerPointerOperands(value, block, depth + 1);
            return address.Classification.IsExact
                ? new(defaultTerm, address.Continuation, FrontendSubsetClassification.Exact)
                : address;
        }
        if (value is IFieldReferenceOperation fieldRef)
        {
            var field = fieldRef.Field;
            if (field.IsStatic)
            { return new(defaultTerm, block, FrontendSubsetClassification.Exact); }
            var implicitThis = IsImplicitThis(fieldRef.Instance) ||
                fieldRef.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
                !_context.Target.IsStatic && field.ContainingType.TypeKind == TypeKind.Struct;
            if (implicitThis)
            {
                if (field.ContainingType.TypeKind == TypeKind.Struct && _context.Receiver is { } self && seenLocals.Add(self.Current))
                { exposed.Add(self.Current); }
                return new(defaultTerm, block, FrontendSubsetClassification.Exact);
            }
            if (field.ContainingType.IsReferenceType)
            {
                var receiver = LowerBodyValue(fieldRef.Instance!, block, depth + 1);
                if (!receiver.Classification.IsExact)
                { return receiver; }
                receiver = Pin(fieldRef.Instance!, receiver);
                var checkedBlock = CheckReceiver(fieldRef, receiver.Value, receiver.Continuation);
                return new(defaultTerm, checkedBlock, FrontendSubsetClassification.Exact);
            }
            var structContainer = LowerFrameworkRefArgument(fieldRef.Instance!, parameter, block, depth + 1, exposed, seenLocals, escapeAddresses);
            return structContainer.Classification.IsExact
                ? new(defaultTerm, structContainer.Continuation, FrontendSubsetClassification.Exact)
                : structContainer;
        }
        if (value is IArrayElementReferenceOperation element)
        {
            var checkCompatibility = parameter == null || parameter.RefKind is RefKind.Ref or RefKind.Out;
            var address = CSharpOperationSemantics.IsModeledElementAccess(element)
                ? ElementAccess(element, null, block, depth + 1, addressOnly: true, readOnlyAddress: !checkCompatibility)
                : LowerWideFrameworkArrayElementAddress(element, block, depth + 1, checkCompatibility);
            return address.Classification.IsExact
                ? new(defaultTerm, address.Continuation, FrontendSubsetClassification.Exact)
                : address;
        }
        if (value is IPropertyReferenceOperation property && IsAdmittedSpanElement(property))
        {
            var address = LowerSpanElement(property, block, depth + 1);
            return address.Classification.IsExact
                ? new(defaultTerm, address.Continuation, FrontendSubsetClassification.Exact)
                : address;
        }
        if (value is IInvocationOperation nested)
        {
            var nestedCall = LowerFrameworkRefCall(nested, block, depth + 1, exposed, seenLocals, escapeAddresses);
            return nestedCall.Classification.IsExact
                ? new(defaultTerm, nestedCall.Continuation, FrontendSubsetClassification.Exact)
                : nestedCall;
        }
        var rvalue = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(value), block, depth + 1);
        return rvalue.Classification.IsExact
            ? new(Pin(value, rvalue.Value, rvalue.Continuation), rvalue.Continuation, FrontendSubsetClassification.Exact)
            : rvalue;
    }

    private TotalBodyValue LowerWideFrameworkArrayElementAddress(IArrayElementReferenceOperation element, IrBlockId block,
        int depth, bool checkCompatibility)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var array = LowerBodyValue(element.ArrayReference, block, depth + 1);
        if (!array.Classification.IsExact)
        { return Approximate(element, array.Continuation, array.Classification.Abstention); }
        array = Pin(element.ArrayReference, array);
        block = array.Continuation;
        foreach (var index in element.Indices)
        {
            var lowered = LowerBodyValue(index, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(element, lowered.Continuation, lowered.Classification.Abstention); }
            block = Pin(index, lowered).Continuation;
        }
        var site = _context.Site(element);
        var outside = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, outside);
        var guard = CSharpOperationSemantics.ElementGuard(_factory, array.Value, null, _factory.Variable(outside));
        var guarded = ApplyClassifiedRule(element, guard, block);
        if (!guarded.Classification.IsExact)
        { return guarded; }
        block = guarded.Continuation;
        if (checkCompatibility)
        { block = GuardArrayCompatibility(element, ((IArrayTypeSymbol)element.ArrayReference.Type!).ElementType, block); }
        return new(guarded.Value, block, guarded.Classification);
    }

    private IrBlockId EmitUnsafeRefWrite(IOperation operation, IMethodSymbol producer, IrTerm value, IrBlockId block,
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposed)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var member = OpaqueCallMember(producer, [value], _factory.BooleanType, out var display);
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, display + ":ref-write");
        _builder!.CallSnapshot(block, site, null, member, null, [value]);
        if (!exposed.IsDefaultOrEmpty)
        { ForgetOutputs(operation, block, exposed); }
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
    }
}
