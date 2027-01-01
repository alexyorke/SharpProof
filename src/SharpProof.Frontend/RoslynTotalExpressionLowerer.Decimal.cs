namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalScalarRule? OpaqueNumericRule(IOperation operation, IrBlockId block, IrTypeId? storage = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        ImmutableArray<IrExceptionKind> faults = operation switch
        {
            IBinaryOperation binary when CSharpOperationSemantics.IsFloatingBinary(binary) =>
                binary.LeftOperand.Type!.SpecialType == SpecialType.System_Decimal
                    ? CSharpOperationSemantics.DecimalFaults(binary.OperatorKind, binary.RightOperand, binary.LeftOperand) : [],
            IUnaryOperation unary when CSharpOperationSemantics.IsFloatingUnary(unary) => [],
            IIncrementOrDecrementOperation increment when CSharpOperationSemantics.IsFloatingIncrement(increment) =>
                increment.Type!.SpecialType == SpecialType.System_Decimal ? [IrExceptionKind.Overflow] : [],
            ICompoundAssignmentOperation compound when CSharpOperationSemantics.FloatingCompoundType(compound, AllowOpaqueCalls) is { } type =>
                type.SpecialType == SpecialType.System_Decimal
                    ? CSharpOperationSemantics.DecimalFaults(compound.OperatorKind, compound.Value) : [],
            IBinaryOperation binary when CSharpOperationSemantics.IsNativeIntegerComparison(binary) => [],
            _ when AllowOpaqueCalls && CSharpOperationSemantics.IsNativeBitwiseOperation(operation) => [],
            _ => default(ImmutableArray<IrExceptionKind>)
        };
        if (faults.IsDefault)
        { return null; }
        var result = storage ?? _context.Type(operation.Type);
        return faults.IsEmpty ? new(Unknown(operation, block, result), [], FrontendSubsetClassification.Exact)
            : DecimalRule(operation, result, faults, block);
    }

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
