namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private GuardedExpression? ReferenceEqualsClause(IInvocationOperation invocation, TotalParameterState state, int depth)
    {
        if (!CSharpOperationSemantics.IsObjectReferenceEquals(invocation.TargetMethod))
        { return null; }
        var values = ImmutableArray.CreateBuilder<GuardedExpression>(2);
        values.Count = 2;
        foreach (var argument in invocation.Arguments)
        { values[argument.Parameter!.Ordinal] = LowerClause(argument.Value, state, depth + 1); }
        var classification = First([values[0].Classification, values[1].Classification]);
        if (classification.IsExact && CSharpOperationSemantics.ComparesComputedStrings(_factory, values[0].Value, values[1].Value))
        { return Failed(invocation, FrontendAbstention.UnsupportedOperationKind); }
        return classification.IsExact ? new(_factory.Binary(IrBinaryOperator.Equal, values[0].Value, values[1].Value),
            And(values[0].SafeCondition, values[1].SafeCondition), classification) : Failed(invocation, classification.Abstention);
    }

    private TotalBodyValue? ReferenceEqualsBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsObjectReferenceEquals(invocation.TargetMethod))
        { return null; }
        var preconditions = MetadataCallee?.Invoke(invocation.TargetMethod);
        var values = ImmutableArray.CreateBuilder<IrTerm>(2);
        values.Count = 2;
        // Roslyn preserves source argument order; ordinals retain named bindings.
        foreach (var argument in invocation.Arguments)
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
            values[argument.Parameter!.Ordinal] = preconditions == null ? lowered.Value : Pin(argument, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        if (preconditions != null)
        { MetadataPreconditions!(invocation, preconditions, values.ToImmutable(), block); }
        return new(_factory.Binary(IrBinaryOperator.Equal, values[0], values[1]), block, FrontendSubsetClassification.Exact);
    }

    private GuardedExpression? IntegerComparisonClause(IInvocationOperation invocation, TotalParameterState state, int depth)
    {
        var primitive = CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod) || _context.IsConstrainedIntegerComparable(invocation);
        if (!primitive && !_context.IsDefaultIntegerComparison(invocation))
        { return null; }
        var left = LowerClause(primitive ? invocation.Instance! : invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0).Value, state, depth + 1);
        var right = LowerClause(invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == (primitive ? 0 : 1)).Value, state, depth + 1);
        var classification = First([left.Classification, right.Classification]);
        var safe = And(left.SafeCondition, right.SafeCondition);
        if (!primitive && !_context.IsDefaultIntegerComparer(invocation.Instance!))
        {
            var receiver = LowerClause(invocation.Instance!, state, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Failed(invocation, receiver.Classification.Abstention); }
            classification = First([classification, receiver.Classification]);
            safe = And(receiver.SafeCondition, And(safe,
                _factory.Binary(IrBinaryOperator.NotEqual, receiver.Value, _factory.Null(receiver.Value.Type))));
        }
        if (!classification.IsExact)
        { return Failed(invocation, classification.Abstention); }
        return CSharpOperationSemantics.HasIntegerComparisonOperands(_factory, left.Value, right.Value)
            ? new(CSharpOperationSemantics.IntegerComparison(_factory, left.Value, right.Value), safe, classification)
            : Failed(invocation, FrontendAbstention.UnsupportedType);
    }

    private TotalBodyValue? IntegerComparisonBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (CSharpOperationSemantics.HasRefComparableReceiver(invocation))
        { return null; }
        var primitive = CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod) || _context.IsConstrainedIntegerComparable(invocation);
        if (!primitive && !_context.IsDefaultIntegerComparison(invocation))
        { return null; }
        // Evaluate Default first, retaining cache initialization effects and faults.
        var receiver = LowerBodyValue(invocation.Instance!, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(invocation, receiver.Continuation, receiver.Classification.Abstention); }
        if (primitive && !_context.IsVariableComparableReceiver(invocation))
        { receiver = Capture(invocation.Instance!, receiver); }
        block = receiver.Continuation;
        var values = ImmutableArray.CreateBuilder<IrTerm>(primitive ? 1 : 2);
        values.Count = primitive ? 1 : 2;
        foreach (var argument in invocation.Arguments)
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
            values[argument.Parameter!.Ordinal] = lowered.Value;
            block = lowered.Continuation;
        }
        // A proven default-or-null receiver still faults when it is null.
        // Invocation arguments have already run before this receiver check.
        if (!primitive)
        {
            block = ApplyRule(invocation, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.NullReference, _factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type)))],
                FrontendSubsetClassification.Exact), block).Continuation;
        }
        var left = receiver.Value;
        if (primitive && _context.IsVariableComparableReceiver(invocation))
        {
            if (_context.ManagedValueReceiverLocation(invocation) is not { } location)
            { return Approximate(invocation, block, FrontendAbstention.UnsupportedOperationKind); }
            left = location;
        }
        var first = primitive ? left : values[0];
        var second = primitive ? values[0] : values[1];
        return CSharpOperationSemantics.HasIntegerComparisonOperands(_factory, first, second)
            ? Capture(invocation, new(CSharpOperationSemantics.IntegerComparison(_factory, first, second), block, FrontendSubsetClassification.Exact))
            : Approximate(invocation, block, FrontendAbstention.UnsupportedType);
    }
}
