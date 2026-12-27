namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // A ref argument names a place. Its value is read after the size argument
    // runs, even when that argument reassigns the local.
    private TotalBodyValue? ArrayResizeBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            !CSharpOperationSemantics.IsArrayResize(invocation.TargetMethod) || invocation.Arguments.Length != 2 ||
            invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0).Value is not
                ILocalReferenceOperation { Type: IArrayTypeSymbol array } local ||
            !CSharpOperationSemantics.IsReferenceDomain(array) ||
            !(CSharpOperationSemantics.IsScalar(array.ElementType) || CSharpOperationSemantics.IsReferenceDomain(array.ElementType)) ||
            !TryReferenceArgumentStorage(local, out var storage))
        { return null; }
        var captures = _context.OwnerCapturedStorage(Spend, Calls);
        if (captures.IsDefault || captures.Contains(local.Local, SymbolEqualityComparer.Default))
        { return null; }

        var size = invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 1).Value;
        var length = LowerBodyValue(size, block, depth + 1);
        if (!length.Classification.IsExact)
        { return Approximate(invocation, length.Continuation, length.Classification.Abstention); }
        length = Pin(size, length);
        block = length.Continuation;
        var old = _factory.Variable(storage);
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
        StoreLocal(invocation, local, storage, new(replacement, publish, FrontendSubsetClassification.Exact));
        _builder.CallWritten.Add(storage);
        _builder.Goto(publish, site, done);
        return new(_factory.Boolean(false), done, FrontendSubsetClassification.Exact);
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
