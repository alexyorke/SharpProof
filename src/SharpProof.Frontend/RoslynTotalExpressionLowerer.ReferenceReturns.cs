namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal Func<IOperation, IMethodSymbol, IOperation?, ImmutableArray<IArgumentOperation>, IrBlockId, int, TotalBodyValue?>? SourceReferenceReturn { get; init; }

    internal TotalBodyValue LowerReferenceAddress(IOperation operation, IrBlockId block, bool readOnly, int depth = 0)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (depth >= 256)
        { return Approximate(operation, block, FrontendAbstention.ExpressionDepthLimit); }
        Spend?.Invoke();
        switch (operation)
        {
            case IParenthesizedOperation parenthesized:
                return LowerReferenceAddress(parenthesized.Operand, block, readOnly, depth + 1);
            case IConversionOperation { OperatorMethod: null, Conversion.IsIdentity: true } conversion:
                return LowerReferenceAddress(conversion.Operand, block, readOnly, depth + 1);
            case IFlowCaptureReferenceOperation capture:
                if (_context.IsReferenceReturnCapture(capture.Id) ||
                    _context.IsThisCapture(capture.Id) && !_context.Target.IsStatic &&
                        _context.Target.ContainingType.TypeKind == TypeKind.Struct ||
                    _context.StorageCaptureSymbol(capture.Id) is IParameterSymbol capturedParameter &&
                        _context.HasParameterStorage(capturedParameter) && capturedParameter.RefKind != RefKind.None)
                { return new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact); }
                return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow);
            case IParameterReferenceOperation parameter:
                return _context.HasParameterStorage(parameter.Parameter) && parameter.Parameter.RefKind != RefKind.None
                    ? new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
                    : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            case IInstanceReferenceOperation instance:
                return instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance &&
                    !_context.Target.IsStatic && _context.Target.ContainingType.TypeKind == TypeKind.Struct
                    ? new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
                    : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            case IFieldReferenceOperation field:
                return LowerFieldReferenceAddress(field, block, readOnly, depth);
            case IArrayElementReferenceOperation element:
                if (CSharpOperationSemantics.IsModeledElementAccess(element))
                { return ElementAccess(element, null, block, depth, addressOnly: true, readOnlyAddress: readOnly); }
                if (IsBoundedWideIndexRead(element))
                { return ElementAccess(element, null, block, depth, addressOnly: true, narrowIndex: true, readOnlyAddress: readOnly); }
                if (LowerUnsignedStructElementAddress(element, block, depth) is { } unsigned)
                { return unsigned; }
                if (LowerArrayIndexAddress(element, block, readOnly, depth) is { } indexed)
                { return indexed; }
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            case IInlineArrayAccessOperation inlineAccess:
                return LowerInlineArrayAddress(inlineAccess, block, readOnly, depth);
            case IPropertyReferenceOperation property:
                if (IsAdmittedSpanElement(property))
                { return LowerSpanElement(property, block, depth); }
                if (IsAdmittedSpanEnumeratorCurrent(property))
                { return LowerSpanEnumeratorCurrent(property, block, depth); }
                if (property.Property.GetMethod is { } getter && (getter.ReturnsByRef || getter.ReturnsByRefReadonly))
                {
                    if (SourceReferenceReturn?.Invoke(property, getter, property.Instance, property.Arguments, block, depth) is { } source)
                    { return source; }
                    if (OpaqueCall(property, getter, property.Instance, property.Arguments, block, depth, allowReferenceReturn: true) is { } opaque)
                    { return opaque; }
                }
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            case IInvocationOperation invocation:
                if (invocation.TargetMethod.ReturnsByRef || invocation.TargetMethod.ReturnsByRefReadonly)
                {
                    if (IsUnsafeNullRef(invocation.TargetMethod) && MetadataCallee?.Invoke(invocation.TargetMethod) == null)
                    { return new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact); }
                    if (InterlockedOrUnsafeRefReturn(invocation, block, depth) is { } frameworkRef)
                    { return frameworkRef; }
                    if (SourceReferenceReturn?.Invoke(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth) is { } source)
                    { return source; }
                    if (OpaqueCall(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth, allowReferenceReturn: true) is { } opaque)
                    { return opaque; }
                }
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            case ILocalReferenceOperation local:
                return local.Local.RefKind != RefKind.None && ElementAliasLocals.TryGetValue(local.Local, out var alias) &&
                    alias.TargetOf(local) is { } target && _boundAliases?.Contains(target) == true
                    ? new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
                    : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
    }

    internal bool IsUnsafeNullRef(IMethodSymbol method)
    {
        return method is { Name: "NullRef", IsStatic: true, Arity: 1, ReturnsByRef: true, Parameters.IsEmpty: true } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType,
                "System.Runtime.CompilerServices.Unsafe", _context.Compilation);
    }

    private TotalBodyValue LowerFieldReferenceAddress(IFieldReferenceOperation field, IrBlockId block, bool readOnly, int depth)
    {
        if (field.Field.IsConst || field.Field.IsVolatile || field.Field.IsFixedSizeBuffer)
        { return Approximate(field, block, FrontendAbstention.UnsupportedOperationKind); }
        if (field.Field.RefKind != RefKind.None)
        {
            if (field.Field.IsStatic || field.Instance == null || !field.Field.ContainingType.IsRefLikeType)
            { return Approximate(field, block, FrontendAbstention.UnsupportedOperationKind); }
            var ownerAddress = LowerReferenceAddress(field.Instance, block, readOnly, depth + 1);
            if (!ownerAddress.Classification.IsExact)
            { return Approximate(field, ownerAddress.Continuation, ownerAddress.Classification.Abstention); }
            var slot = _context.Temporary(_factory.ObjectType);
            _builder!.Havoc(ownerAddress.Continuation, _context.Site(field), IrHavocKind.Variables, IrHavocOrigin.Approximation, slot);
            return new(_factory.Boolean(true), ownerAddress.Continuation, FrontendSubsetClassification.Exact);
        }
        if (field.Field.IsStatic)
        {
            var owner = field.Field.ContainingType;
            if (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner) ||
                SymbolEqualityComparer.Default.Equals(owner, _initializedAtEntry))
            { return new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact); }
            var initializer = UnknownStaticInitializer?.Invoke(owner);
            if (initializer == null && field == LeadingInitialization)
            {
                initializer = Calls?.TryTakeLeadingInitializer(owner);
                if (initializer != null)
                { _initializedAtEntry = owner; }
            }
            if (initializer == null)
            { return Approximate(field, block, FrontendAbstention.UnsupportedOperationKind); }
            var initialized = EmitOpaqueCall(field, initializer, [], block, null, IrOpaqueCallEffects.All);
            return new(_factory.Boolean(true), initialized.Continuation, FrontendSubsetClassification.Exact);
        }
        if (field.Instance == null)
        { return Approximate(field, block, FrontendAbstention.UnsupportedOperationKind); }
        if (field.Field.ContainingType.IsReferenceType)
        {
            if (IsImplicitThis(field.Instance))
            { return new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact); }
            var receiver = LowerBodyValue(field.Instance, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(field, receiver.Continuation, receiver.Classification.Abstention); }
            return new(_factory.Boolean(true), CheckReceiver(field, receiver.Value, receiver.Continuation),
                FrontendSubsetClassification.Exact);
        }
        return LowerReferenceAddress(field.Instance, block, readOnly, depth + 1);
    }

    private bool IsLongStructVectorAccess(IArrayElementReferenceOperation access)
    {
        return _context.ProjectsReferenceAddress && access.Indices.Length == 1 &&
            access.Indices[0].Type?.SpecialType == SpecialType.System_Int64 &&
            access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true } vector &&
            (vector.ElementType.TypeKind == TypeKind.Struct ||
                vector.ElementType is IArrayTypeSymbol { IsSZArray: true, ElementType.TypeKind: TypeKind.Struct });
    }

    private TotalBodyValue? LowerArrayIndexAddress(IArrayElementReferenceOperation access, IrBlockId block, bool readOnly, int depth)
    {
        var compilation = _context.Compilation ?? access.SemanticModel?.Compilation;
        var longIndex = IsLongStructVectorAccess(access);
        if (!AllowOpaqueCalls || access.Indices.Length != 1 ||
            access.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } arrayType ||
            !CSharpOperationSemantics.IsAdmittedReferenceReturnType(arrayType.ElementType) ||
            !longIndex && !CSharpOperationSemantics.IsBoundFrameworkType(access.Indices[0].Type, "System.Index", compilation))
        { return null; }
        var receiver = LowerBodyValue(access.ArrayReference, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(access.ArrayReference, receiver);
        block = receiver.Continuation;
        IrTerm? index = null;
        IrTerm? outside = null;
        var argument = access.Indices[0];
        if (longIndex)
        {
            var lowered = LowerBodyValue(argument, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            outside = LongIndexOutside(access, receiver.Value, lowered.Value, ref block);
        }
        else if (SliceBound(argument) is { } bound)
        {
            var lowered = LowerBodyValue(bound.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            if (bound.FromEnd)
            { outside = Outside(lowered.Value, _factory.Integer(1), _factory.Length(receiver.Value)); }
            else
            { index = lowered.Value; }
        }
        else
        {
            var lowered = LowerBodyValue(argument, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            outside = Unknown(access, block);
        }
        var guard = CSharpOperationSemantics.ElementGuard(_factory, receiver.Value, index, outside);
        block = ApplyRule(access, guard, block).Continuation;
        if (!readOnly && CSharpOperationSemantics.ArrayStoreNeedsCompatibility(arrayType.ElementType))
        {
            var mismatch = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, mismatch);
            block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.Unknown, _factory.Variable(mismatch))], FrontendSubsetClassification.Exact), block).Continuation;
        }
        return new(_factory.Boolean(true), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? LowerUnsignedStructElementAddress(IArrayElementReferenceOperation access, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls || !_context.ProjectsReferenceAddress ||
            access.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true, ElementType.TypeKind: TypeKind.Struct } ||
            access.Indices.Length != 1 || access.Indices[0].Type?.SpecialType != SpecialType.System_UInt64)
        { return null; }

        var receiver = LowerBodyValue(access.ArrayReference, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(access.ArrayReference, receiver);
        var index = LowerBodyValue(access.Indices[0], receiver.Continuation, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(access, index.Continuation, index.Classification.Abstention); }

        // The checked conversion to a signed native index runs before the
        // array's null and bounds checks. Only the narrower limit depends on bitness.
        var position = index.Value;
        var exceeds64 = _factory.Binary(IrBinaryOperator.GreaterThan, position, _factory.Integer(position.Type, long.MaxValue));
        var exceeds32 = _factory.Binary(IrBinaryOperator.GreaterThan, position, _factory.Integer(position.Type, int.MaxValue));
        var overflow = Or(exceeds64, And(exceeds32, Unknown(access, index.Continuation)));
        block = ApplyFaults(access, [new(IrExceptionKind.Overflow, overflow)], index.Continuation);
        var length = _factory.Cast(position.Type, _factory.Length(receiver.Value));
        var outside = _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, position, length);
        return ApplyRule(access, CSharpOperationSemantics.ElementGuard(_factory, receiver.Value, null, outside), block);
    }

    private TotalBodyValue LowerInlineArrayAddress(IInlineArrayAccessOperation access, IrBlockId block, bool readOnly, int depth)
    {
        if (access.Argument.Type?.SpecialType != SpecialType.System_Int32 || access.Instance.Type is not INamedTypeSymbol owner)
        { return Approximate(access, block, FrontendAbstention.UnsupportedOperationKind); }
        var attribute = owner.GetAttributes().FirstOrDefault(item =>
            CSharpOperationSemantics.IsBoundFrameworkType(item.AttributeClass,
                "System.Runtime.CompilerServices.InlineArrayAttribute", _context.Compilation));
        if (attribute is not { ConstructorArguments.Length: 1 } || attribute.ConstructorArguments[0].Value is not int length || length <= 0)
        { return Approximate(access, block, FrontendAbstention.UnsupportedOperationKind); }
        var target = LowerReferenceAddress(access.Instance, block, readOnly, depth + 1);
        if (!target.Classification.IsExact)
        { return Approximate(access, target.Continuation, target.Classification.Abstention); }
        var index = LowerBodyValue(access.Argument, target.Continuation, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(access, index.Continuation, index.Classification.Abstention); }
        var outside = _factory.Binary(IrBinaryOperator.OrElse,
            _factory.Binary(IrBinaryOperator.LessThan, index.Value, _factory.Integer(0)),
            _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index.Value, _factory.Integer(length)));
        var guard = new TotalScalarRule(_factory.Boolean(true), [new(IrExceptionKind.IndexOutOfRange, outside)],
            FrontendSubsetClassification.Exact);
        return new(_factory.Boolean(true), ApplyRule(access, guard, index.Continuation).Continuation,
            FrontendSubsetClassification.Exact);
    }
}
