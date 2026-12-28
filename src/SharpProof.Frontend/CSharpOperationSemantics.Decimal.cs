namespace SharpProof.Frontend;

// Built-in decimal operators run no user code, write nothing and allocate
// nothing, but some throw. The values they compute are unknown to the IR.
internal static partial class CSharpOperationSemantics
{
    internal static bool IsDecimalBinary(IBinaryOperation binary)
    {
        binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
        return binary is { IsLifted: false, OperatorMethod: null } &&
            binary.LeftOperand.Type?.SpecialType == SpecialType.System_Decimal &&
            binary.RightOperand.Type?.SpecialType == SpecialType.System_Decimal &&
            binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder or BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or
                BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or
                BinaryOperatorKind.GreaterThanOrEqual;
    }

    internal static bool IsDecimalUnary(IUnaryOperation unary)
    {
        unary = RepositoryParameterGuard.NotNull(unary, nameof(unary));
        return unary is { IsLifted: false, OperatorMethod: null, OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus } &&
            unary.Type?.SpecialType == SpecialType.System_Decimal && unary.Operand.Type?.SpecialType == SpecialType.System_Decimal;
    }

    internal static bool IsDecimalIncrement(IIncrementOrDecrementOperation increment)
    {
        increment = RepositoryParameterGuard.NotNull(increment, nameof(increment));
        return increment is { IsLifted: false, OperatorMethod: null } && increment.Type?.SpecialType == SpecialType.System_Decimal;
    }

    internal static bool IsDecimalCompound(ICompoundAssignmentOperation compound, bool allowLifted)
    {
        compound = RepositoryParameterGuard.NotNull(compound, nameof(compound));
        // Lifted decimal stores use direct variable storage, including the
        // capture Roslyn uses for a branching right operand.
        var lifted = compound.IsLifted && allowLifted &&
            compound.Target is ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation;
        var result = lifted ? CompilerIdentityBridge.GetNullableUnderlyingType(compound.Type) : compound.Type;
        var target = lifted ? CompilerIdentityBridge.GetNullableUnderlyingType(compound.Target.Type) : compound.Target.Type;
        return compound is { OperatorMethod: null, InConversion.IsUserDefined: false, OutConversion.IsUserDefined: false } &&
            result?.SpecialType == SpecialType.System_Decimal && target?.SpecialType == SpecialType.System_Decimal &&
            compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder;
    }

    // What a decimal arithmetic operator may throw. Decimal overflows in every
    // context, checked or not. `/` and `%` also reject a zero divisor, which a
    // nonzero constant is not. Comparisons and unary `+` and `-` never throw.
    internal static ImmutableArray<IrExceptionKind> DecimalFaults(BinaryOperatorKind kind, IOperation? divisor)
    {
        return kind switch
        {
            BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply => [IrExceptionKind.Overflow],
            BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder =>
                divisor?.ConstantValue is { HasValue: true, Value: decimal value } && value != 0
                    ? [IrExceptionKind.Overflow]
                    : [IrExceptionKind.DivideByZero, IrExceptionKind.Overflow],
            _ => []
        };
    }
}
