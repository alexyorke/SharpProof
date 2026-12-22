namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsFloatingPoint(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;
    }

    // Built-in integer conversions to these types round or preserve the value
    // without overflow. Widening float to double is also nonthrowing.
    internal static bool IsOpaqueFloatingConversion(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion is { IsTryCast: false, OperatorMethod: null } &&
            conversion.Conversion is { Exists: true, IsNumeric: true, IsUserDefined: false, IsNullable: false } &&
            IsFloatingPoint(conversion.Type) &&
            conversion.Operand.Type is { TypeKind: not TypeKind.Enum } source &&
            (TryGetScalarInteger(source.SpecialType, out _) ||
                source.SpecialType == SpecialType.System_Single && conversion.Type!.SpecialType == SpecialType.System_Double);
    }

    // IEEE 754 operations never throw, in a checked context too. Decimal ones can, so decimal is not among them.
    internal static bool IsIeeeFloatingPoint(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
    }

    // A built-in operator on two float or two double values. The result is
    // unknown to the IR, so nothing is assumed about NaN, rounding or order.
    internal static bool IsFloatingBinary(IBinaryOperation binary)
    {
        binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
        return binary is { IsLifted: false, OperatorMethod: null } && IsIeeeFloatingPoint(binary.LeftOperand.Type) &&
            binary.RightOperand.Type?.SpecialType == binary.LeftOperand.Type!.SpecialType &&
            binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder or BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or
                BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or
                BinaryOperatorKind.GreaterThanOrEqual;
    }

    internal static bool IsFloatingUnary(IUnaryOperation unary)
    {
        unary = RepositoryParameterGuard.NotNull(unary, nameof(unary));
        return unary is { IsLifted: false, OperatorMethod: null, OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus } &&
            IsIeeeFloatingPoint(unary.Type) && IsIeeeFloatingPoint(unary.Operand.Type);
    }

    internal static bool IsFloatingIncrement(IIncrementOrDecrementOperation increment)
    {
        increment = RepositoryParameterGuard.NotNull(increment, nameof(increment));
        return increment is { IsLifted: false, OperatorMethod: null } && IsIeeeFloatingPoint(increment.Type);
    }

    internal static bool IsFloatingCompound(ICompoundAssignmentOperation compound)
    {
        compound = RepositoryParameterGuard.NotNull(compound, nameof(compound));
        return compound is { IsLifted: false, OperatorMethod: null } && IsIeeeFloatingPoint(compound.Type) &&
            IsIeeeFloatingPoint(compound.Target.Type) && !compound.InConversion.IsUserDefined && !compound.OutConversion.IsUserDefined &&
            compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder;
    }

    // Constants, relations and their combinations only compare the value: no member is read and nothing is bound.
    internal static bool IsFloatingValuePattern(IPatternOperation pattern, int depth)
    {
        pattern = RepositoryParameterGuard.NotNull(pattern, nameof(pattern));
        return depth < 256 && pattern switch
        {
            IConstantPatternOperation or IRelationalPatternOperation or IDiscardPatternOperation => true,
            INegatedPatternOperation negated => IsFloatingValuePattern(negated.Pattern, depth + 1),
            IBinaryPatternOperation both => IsFloatingValuePattern(both.LeftPattern, depth + 1) &&
                IsFloatingValuePattern(both.RightPattern, depth + 1),
            _ => false
        };
    }
}
