namespace SharpProof.Frontend;

// Built-in decimal operators: after their operands, an unknown result, or one
// of the exceptions the operator can throw. Which of the two is unknown, so no
// claim and no concrete refutation rests on it.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? DecimalOperator(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var faults = operation switch
        {
            IBinaryOperation binary when CSharpOperationSemantics.IsDecimalBinary(binary) =>
                CSharpOperationSemantics.DecimalFaults(binary.OperatorKind, binary.RightOperand),
            IUnaryOperation unary when CSharpOperationSemantics.IsDecimalUnary(unary) => [],
            _ => default(ImmutableArray<IrExceptionKind>)
        };
        return faults.IsDefault ? null
            : ApplyRule(operation, DecimalRule(operation, _context.Type(operation.Type), faults, block), block);
    }

    // The result and the fault conditions are chosen before the first branch.
    private TotalScalarRule DecimalRule(IOperation operation, IrTypeId type, ImmutableArray<IrExceptionKind> faults, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(faults.IsDefault, nameof(faults), "Array must be initialized.");
        var value = Unknown(operation, block, type);
        var throws = ImmutableArray.CreateBuilder<TotalThrow>(faults.Length);
        foreach (var kind in faults)
        { throws.Add(new(kind, Unknown(operation, block, _factory.BooleanType))); }
        return new(value, throws.MoveToImmutable(), FrontendSubsetClassification.Exact);
    }
}
