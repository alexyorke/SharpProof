namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private Cost CallableBodyCore(IMethodSymbol method, IOperation body, int depth)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        _cancellation.ThrowIfCancellationRequested();
        var closure = RootParameterClosurePlan.TryCreate(method, _compilation, _cancellation);
        if (closure != null)
        {
            _rootClosures.Add(method, closure);
            try
            {
                var frame = Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Object(closure.Fields)));
                return frame.Add(Visit(body, depth));
            }
            finally { _rootClosures.Remove(method); }
        }
        if (method.IsGenericMethod || method.ContainingType.IsGenericType ||
            body is not IBlockOperation { Operations.Length: >= 2 } block ||
            block.Operations[0] is not IConditionalOperation { WhenFalse: null } guard ||
            BodyOperations(guard.WhenTrue) is not { Length: 1 } exit ||
            exit[exit.Length - 1] is not IReturnOperation terminal ||
            guard.Condition is not IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThanOrEqual, OperatorMethod: null } condition ||
            condition.LeftOperand is not IParameterReferenceOperation rank ||
            !IsCounterInteger(rank.Parameter.Type.SpecialType) ||
            IntegerConstant(condition.RightOperand) != 0 ||
            (block.Operations[block.Operations.Length - 1] switch
            {
                IExpressionStatementOperation statement => statement.Operation,
                IReturnOperation returned => returned.ReturnedValue,
                _ => null
            }) is not IInvocationOperation { IsVirtual: false } tail ||
            !SymbolEqualityComparer.Default.Equals(tail.TargetMethod, method))
        { return Visit(body, depth); }
        if (Visit(terminal, depth + 1).Program.Kind != ResourceProgramKind.Zero)
        { return Unknown("RecursiveCostUnknown"); }
        var step = tail.Arguments.FirstOrDefault(argument => SymbolEqualityComparer.Default.Equals(argument.Parameter, rank.Parameter));
        if (tail.Arguments.Any(argument => argument != step &&
            (argument.Parameter is null || argument.Value is not IParameterReferenceOperation forwarded ||
                !SymbolEqualityComparer.Default.Equals(forwarded.Parameter, argument.Parameter))))
        { return Unknown("UnsupportedRecursiveArguments"); }
        if (Size(rank) is not { } size ||
            step?.Value is not IBinaryOperation { OperatorMethod: null, LeftOperand: IParameterReferenceOperation current } progress ||
            !SymbolEqualityComparer.Default.Equals(current.Parameter, rank.Parameter) ||
            IntegerConstant(progress.RightOperand) is not { } amount || amount <= 0 ||
            amount > CounterIntegerMaximum(rank.Parameter.Type.SpecialType) ||
            !SymbolEqualityComparer.Default.Equals(progress.Type, rank.Parameter.Type))
        { return Unknown("UnprovedRecursiveProgress"); }
        var activations = progress.OperatorKind switch
        {
            BinaryOperatorKind.Subtract => DivideCeiling(size, amount),
            BinaryOperatorKind.Divide when amount > 1 => GeometricCount(size, amount, descending: true),
            _ => null
        };
        if (activations is null)
        { return Unknown("UnprovedRecursiveProgress"); }
        if (BudgetExhausted(depth))
        { return Unknown("AnalysisBudgetExceeded"); }
        var rankProof = new ResourceLoopRank(LoopRankKind(progress.OperatorKind), size.Expression, ResourceExpression.Zero,
            amount, CounterIntegerWidth(rank.Parameter.Type.SpecialType), progress.IsChecked);
        var prefix = Sequence(block.Operations.Skip(1).Take(block.Operations.Length - 2), depth + 1);
        if (tail.Instance is { } receiver)
        { prefix = prefix.Add(Visit(receiver, depth + 1)); }
        return prefix.Scale(activations, rankProof, ResourceRepeatKind.TailRecurrence);
    }
}
