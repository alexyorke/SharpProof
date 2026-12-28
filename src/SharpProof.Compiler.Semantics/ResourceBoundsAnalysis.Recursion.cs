using System.Numerics;

namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private static bool EmptyReturn(IOperation operation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        return operation is IReturnOperation { ReturnedValue: null } ||
            operation is IBlockOperation { Operations.Length: 1 } block &&
            block.Operations[0] is IReturnOperation { ReturnedValue: null };
    }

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
                var frame = new Cost(Bound.Zero, Bound.Zero, Bound.Zero, ResourceProgram.Managed(ResourceAllocationShape.Object(closure.Fields)));
                return frame.Add(Visit(body, depth));
            }
            finally { _rootClosures.Remove(method); }
        }
        if (!method.IsStatic || !method.ReturnsVoid || method.IsGenericMethod || method.ContainingType.IsGenericType ||
            !method.ContainingType.StaticConstructors.IsEmpty ||
            body is not IBlockOperation block || block.Operations.Length < 2 ||
            block.Operations[0] is not IConditionalOperation { WhenFalse: null } guard ||
            !EmptyReturn(guard.WhenTrue) ||
            guard.Condition is not IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThanOrEqual, OperatorMethod: null } condition ||
            condition.LeftOperand is not IParameterReferenceOperation rank ||
            rank.Parameter.Type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64) ||
            IntegerConstant(condition.RightOperand) != 0 ||
            block.Operations[block.Operations.Length - 1] is not IExpressionStatementOperation { Operation: IInvocationOperation tail } ||
            !SymbolEqualityComparer.Default.Equals(tail.TargetMethod, method))
        { return Visit(body, depth); }
        var size = Size(rank);
        if (size is null)
        { return Unknown("UnprovedRecursiveProgress"); }
        Bound? activations = null;
        ResourceLoopRank? rankProof = null;
        foreach (var argument in tail.Arguments)
        {
            if (argument.Parameter is not { } parameter)
            { return Unknown("UnsupportedRecursiveArguments"); }
            if (!SymbolEqualityComparer.Default.Equals(parameter, rank.Parameter))
            {
                if (argument.Value is not IParameterReferenceOperation forwarded ||
                    !SymbolEqualityComparer.Default.Equals(forwarded.Parameter, parameter))
                { return Unknown("UnsupportedRecursiveArguments"); }
                continue;
            }
            if (argument.Value is not IBinaryOperation { OperatorMethod: null } progress ||
                progress.LeftOperand is not IParameterReferenceOperation current ||
                !SymbolEqualityComparer.Default.Equals(current.Parameter, parameter) ||
                IntegerConstant(progress.RightOperand) is not { } amount || amount <= 0)
            { return Unknown("UnprovedRecursiveProgress"); }
            var maximum = rank.Parameter.Type.SpecialType == SpecialType.System_Int32
                ? new BigInteger(int.MaxValue) : new BigInteger(long.MaxValue);
            if (amount > maximum || !SymbolEqualityComparer.Default.Equals(progress.Type, rank.Parameter.Type))
            { return Unknown("UnprovedRecursiveProgress"); }
            activations = progress.OperatorKind switch
            {
                BinaryOperatorKind.Subtract => DivideCeiling(size, amount),
                BinaryOperatorKind.Divide when amount > 1 => GeometricCount(size, amount, descending: true),
                _ => null
            };
            rankProof = new ResourceLoopRank(progress.OperatorKind == BinaryOperatorKind.Subtract
                ? ResourceLoopKind.DecreasingSubtract : ResourceLoopKind.DecreasingDivide,
                size.Expression, ResourceExpression.Zero, amount,
                rank.Parameter.Type.SpecialType == SpecialType.System_Int32 ? 32 : 64, progress.IsChecked);
        }
        if (activations is null || rankProof is null)
        { return Unknown("UnprovedRecursiveProgress"); }
        if (--_remaining < 0 || depth > 128)
        { return Unknown("AnalysisBudgetExceeded"); }
        var prefix = Sequence(block.Operations.Skip(1).Take(block.Operations.Length - 2), depth + 1);
        return prefix.Scale(activations, rankProof, ResourceRepeatKind.TailRecurrence);
    }
}
