namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // A ref argument names a place. A field's receiver is evaluated and checked
    // at the argument, but the array in that place is read only after both
    // arguments have run. The size expression can itself replace the array.
    private TotalBodyValue? ArrayResizeBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            !CSharpOperationSemantics.IsArrayResize(invocation.TargetMethod) || invocation.Arguments.Length != 2)
        { return null; }
        var location = invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0);
        if (location.Value.Type is not IArrayTypeSymbol array ||
            !CSharpOperationSemantics.IsReferenceDomain(array) ||
            !(CSharpOperationSemantics.IsScalar(array.ElementType) || CSharpOperationSemantics.IsReferenceDomain(array.ElementType) ||
                array.ElementType.SpecialType is SpecialType.System_Single or SpecialType.System_Double ||
                array.ElementType is ITypeParameterSymbol { AllowsRefLikeType: false } ||
                array.ElementType is { TypeKind: TypeKind.Struct, IsRefLikeType: false, OriginalDefinition.SpecialType: SpecialType.None }))
        { return null; }
        var local = location.Value as ILocalReferenceOperation;
        var field = location.Value as IFieldReferenceOperation ?? _context.CapturedField(location.Value);
        IrVarId storage = default;
        if (local != null)
        {
            if (!TryReferenceArgumentStorage(local, out storage))
            { return null; }
            var captures = _context.OwnerCapturedStorage(Spend, Calls);
            if (captures.IsDefault || captures.Contains(local.Local, SymbolEqualityComparer.Default))
            { return null; }
        }
        else if (field is { Instance: null, Field: { IsStatic: true, RefKind: RefKind.None } shared })
        {
            // Only an already admitted initializer can be skipped at the ref argument.
            if (!CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(shared) || !IsInitializedStaticWrite(shared))
            { return null; }
        }
        else if (field is not { Instance: { } instance, Field: { IsStatic: false, RefKind: RefKind.None } member } ||
            !CSharpOperationSemantics.IsSupportedFieldRead(member) ||
            !CSharpOperationSemantics.IsSupportedFieldWrite(member, _context.Target.ContainingAssembly) ||
            location.Value is IFlowCaptureReferenceOperation && !IsImplicitThis(instance))
        { return null; }

        var sizeArgument = invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 1);
        var size = sizeArgument.Value;
        IrTerm? receiver = null;
        if (field?.Instance != null && location.Syntax.SpanStart < sizeArgument.Syntax.SpanStart)
        {
            var evaluated = ResizeReceiver(field, block, depth);
            if (!evaluated.Classification.IsExact)
            { return evaluated; }
            receiver = evaluated.Value;
            block = evaluated.Continuation;
        }
        var length = LowerBodyValue(size, block, depth + 1);
        if (!length.Classification.IsExact)
        { return Approximate(invocation, length.Continuation, length.Classification.Abstention); }
        length = Pin(size, length);
        block = length.Continuation;
        if (field?.Instance != null && receiver == null)
        {
            // Named arguments may put newSize before the field.
            var evaluated = ResizeReceiver(field, block, depth);
            if (!evaluated.Classification.IsExact)
            { return evaluated; }
            receiver = evaluated.Value;
            block = evaluated.Continuation;
        }
        var old = field == null ? _factory.Variable(storage)
            : field.Field.IsStatic ? FieldRead(field, field.Field, null, block, depth).Value
            : Pin(field, _factory.PureOpaque(FieldMember(field.Field)!.Value, AsObject(receiver!)), block);
        if (size.ConstantValue is not { HasValue: true, Value: int and >= 0 })
        {
            // A negative size fails before the ref is written. The exception
            // message can run framework resource and culture callbacks.
            var invalid = _factory.Binary(IrBinaryOperator.LessThan, length.Value, _factory.Integer(0));
            block = ApplyRule(invocation, new TotalScalarRule(_factory.Boolean(false),
                [new(IrExceptionKind.ArgumentOutOfRange, invalid)], FrontendSubsetClassification.Exact), block,
                thrown => ScalarExceptionResourceEffects(invocation, [old, length.Value], thrown)).Continuation;
        }

        var site = _context.Site(invocation);
        var replace = _builder!.CreateBlock("array-resize:replace");
        var done = _builder.CreateBlock("array-resize:done");
        var present = _factory.Binary(IrBinaryOperator.NotEqual, old, _factory.Null(old.Type));
        var unchanged = And(present, _factory.Binary(IrBinaryOperator.Equal, _factory.Length(old), length.Value));
        _builder.Branch(block, site, unchanged, done, replace);

        // A null input always gets a new array, even for length zero.
        replace = ExceedsMaximumArrayLength(invocation, size, length.Value, replace);
        var target = _context.Temporary(old.Type);
        _builder.Allocate(replace, site, old.Type, target, length.Value);
        var replacement = _factory.Variable(target);
        var copy = _builder.CreateBlock("array-resize:copy");
        var publish = _builder.CreateBlock("array-resize:publish");
        var nonempty = And(present, And(_factory.Binary(IrBinaryOperator.GreaterThan, _factory.Length(old), _factory.Integer(0)),
            _factory.Binary(IrBinaryOperator.GreaterThan, length.Value, _factory.Integer(0))));
        _builder.Branch(replace, site, nonempty, copy, publish);
        CopyResizedElements(invocation, array, size, old, replacement, copy);
        _builder.Goto(copy, site, publish);
        if (field == null)
        {
            StoreLocal(invocation, local!, storage, new(replacement, publish, FrontendSubsetClassification.Exact));
            _builder.CallWritten.Add(storage);
        }
        else if (field.Field.IsStatic)
        { Store(publish, site, IrWriteRegion.Static, field.Field, null, replacement); }
        else
        {
            var region = field.Instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
            Store(publish, ReceiverWriteSite(invocation, field.Instance), region, field.Field, receiver, replacement);
        }
        _builder.Goto(publish, site, done);
        return new(_factory.Boolean(false), done, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue ResizeReceiver(IFieldReferenceOperation field, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (IsImplicitThis(field.Instance))
        {
            return _context.ReceiverValue() is { } self
                ? new(self, block, FrontendSubsetClassification.Exact)
                : Approximate(field, block, FrontendAbstention.UnsupportedOperationKind);
        }
        var receiver = LowerBodyValue(field.Instance!, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return receiver; }
        receiver = Pin(field.Instance!, receiver);
        return new(receiver.Value, CheckReceiver(field, receiver.Value, receiver.Continuation), FrontendSubsetClassification.Exact);
    }

    // Read only the shared prefix. Keep small scalar copies precise, and use
    // the existing effect-only element store for dynamic or reference copies.
    private void CopyResizedElements(IInvocationOperation invocation, IArrayTypeSymbol array, IOperation size,
        IrTerm old, IrTerm replacement, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.FreshWriteSite(invocation);
        if (!CSharpOperationSemantics.IsScalar(array.ElementType) ||
            size.ConstantValue is not { HasValue: true, Value: int count and >= 0 and <= 16 })
        {
            ElementWrite(block, site, replacement);
            return;
        }
        var zero = CSharpOperationSemantics.DefaultValue(_factory, _context.Type(array.ElementType));
        for (var i = 0; i < count; i++)
        {
            var index = _factory.Integer(i);
            var retained = _factory.Binary(IrBinaryOperator.LessThan, index, _factory.Length(old));
            var value = _factory.Conditional(retained, _factory.SequenceAccess(old, index), zero);
            _builder!.ElementStore(block, site, replacement, index, value);
        }
    }
}
