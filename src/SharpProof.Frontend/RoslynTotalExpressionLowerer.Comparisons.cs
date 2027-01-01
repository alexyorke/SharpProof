namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrBinaryOperator? EqualityOperator(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (method.IsStatic != (invocation.Instance == null) || method.Parameters.Length != invocation.Arguments.Length ||
            invocation.Arguments.Any(static argument => argument.Parameter == null))
        { return null; }
        if (CSharpOperationSemantics.IsObjectReferenceEquals(method))
        { return IrBinaryOperator.Equal; }
        var compilation = _context.Compilation ?? invocation.SemanticModel?.Compilation;
        return CSharpOperationSemantics.IsStringEqualityMethod(method) && invocation.Arguments.All(argument =>
            argument.Parameter!.Type.SpecialType == SpecialType.System_String ||
            argument.Value.ConstantValue is { HasValue: true, Value: (int)StringComparison.Ordinal } &&
                CSharpOperationSemantics.IsBoundFrameworkType(argument.Parameter!.Type, "System.StringComparison", compilation))
            ? IrBinaryOperator.StringEquals : null;
    }

    private GuardedExpression? EqualityClause(IInvocationOperation invocation, TotalParameterState state, int depth)
    {
        if (EqualityOperator(invocation) is not { } comparison)
        { return null; }
        var first = invocation.Instance ?? invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0).Value;
        var second = invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == (invocation.Instance == null ? 1 : 0)).Value;
        var left = LowerClause(first, state, depth + 1);
        var right = LowerClause(second, state, depth + 1);
        var classification = First([left.Classification, right.Classification]);
        if (!classification.IsExact)
        { return Failed(invocation, classification.Abstention); }
        if (comparison == IrBinaryOperator.Equal && CSharpOperationSemantics.ComparesComputedStrings(_factory, left.Value, right.Value))
        { return Failed(invocation, FrontendAbstention.UnsupportedOperationKind); }
        var safe = And(left.SafeCondition, right.SafeCondition);
        if (invocation.Instance != null)
        { safe = And(safe, Not(_factory.Binary(IrBinaryOperator.Equal, left.Value, _factory.Null(left.Value.Type)))); }
        return new(_factory.Binary(comparison, left.Value, right.Value), safe, classification);
    }

    private TotalBodyValue? EqualityBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (EqualityOperator(invocation) is not { } comparison)
        { return null; }
        var preconditions = MetadataCallee?.Invoke(invocation.TargetMethod);
        IrTerm? receiver = null;
        if (invocation.Instance is { } instance)
        {
            var value = LowerBodyValue(instance, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(invocation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            receiver = Pin(instance, value.Value, block);
        }
        var values = ImmutableArray.CreateBuilder<IrTerm>(invocation.Arguments.Length);
        values.Count = invocation.Arguments.Length;
        foreach (var argument in invocation.Arguments)
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            values[argument.Parameter!.Ordinal] = Pin(argument, lowered.Value, block);
        }
        if (receiver != null)
        { block = CheckReceiver(invocation, receiver, block); }
        if (preconditions != null)
        { MetadataPreconditions!(invocation, preconditions, values.ToImmutable(), block); }
        return new(_factory.Binary(comparison, receiver ?? values[0], values[receiver == null ? 1 : 0]), block,
            FrontendSubsetClassification.Exact);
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
