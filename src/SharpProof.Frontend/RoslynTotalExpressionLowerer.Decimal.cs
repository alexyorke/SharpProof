namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalScalarRule? OpaqueNumericRule(IOperation operation, IrBlockId block, IrTypeId? storage = null, IrTypeId? operand = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        ImmutableArray<IrExceptionKind> faults = operation switch
        {
            IBinaryOperation binary when CSharpOperationSemantics.IsFloatingBinary(binary) =>
                binary.LeftOperand.Type!.SpecialType == SpecialType.System_Decimal
                    ? CSharpOperationSemantics.DecimalFaults(binary.OperatorKind, binary.RightOperand, binary.LeftOperand) : [],
            IUnaryOperation unary when CSharpOperationSemantics.IsFloatingUnary(unary) => [],
            IIncrementOrDecrementOperation increment when CSharpOperationSemantics.FloatingIncrementType(increment, AllowOpaqueCalls) is { } type =>
                type.SpecialType == SpecialType.System_Decimal ? [IrExceptionKind.Overflow] : [],
            ICompoundAssignmentOperation compound when CSharpOperationSemantics.FloatingCompoundType(compound, AllowOpaqueCalls) is { } type =>
                type.SpecialType == SpecialType.System_Decimal
                    ? CSharpOperationSemantics.DecimalFaults(compound.OperatorKind, compound.Value) : [],
            _ => default(ImmutableArray<IrExceptionKind>)
        };
        if (faults.IsDefault)
        { return NativeIntegerRule(operation, block, storage, operand); }
        return faults.IsEmpty ? new(Unknown(operation, block, storage ?? _context.Type(operation.Type)), [], FrontendSubsetClassification.Exact)
            : DecimalRule(operation, storage ?? _context.Type(operation.Type), faults, block);
    }

    private TotalScalarRule DecimalRule(IOperation operation, IrTypeId type, ImmutableArray<IrExceptionKind> faults, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(faults.IsDefault, nameof(faults), "Array must be initialized.");
        var value = Unknown(operation, block, type);
        return new(value,
            faults.Select(kind => new TotalThrow(kind, Unknown(operation, block))).ToImmutableArray(),
            FrontendSubsetClassification.Exact);
    }
}
