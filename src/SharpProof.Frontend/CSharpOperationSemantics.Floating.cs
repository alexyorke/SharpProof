namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsFloatingPoint(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;
    }

    internal static bool IsNativeInteger(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
    }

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

    internal static bool IsValueChangingConversion(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion is { IsTryCast: false, OperatorMethod: null } &&
            conversion.Conversion is { Exists: true, IsUserDefined: false, IsNullable: false } &&
            conversion.Operand.Type is { } source && conversion.Type is { } target &&
            (conversion.Conversion.IsNumeric || IsEnum(source) || IsEnum(target)) &&
            (IsFloatingPoint(source) && (IsFloatingPoint(target) || TryGetScalarInteger(ScalarSpecialType(target), out _)) ||
                IsEnum(source) && IsFloatingPoint(target));
    }

    internal static bool ConversionMayOverflow(ITypeSymbol source, ITypeSymbol target, bool isChecked)
    {
        source = RepositoryParameterGuard.NotNull(source, nameof(source));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        if (IsNativeInteger(source) || IsNativeInteger(target))
        {
            if (IsFloatingPoint(target))
            { return false; }
            if (source.SpecialType == SpecialType.System_Decimal)
            { return true; }
            if (!isChecked)
            { return false; }
            if (IsFloatingPoint(source))
            { return true; }
            if (IsNativeInteger(source) && IsNativeInteger(target))
            { return source.SpecialType != target.SpecialType; }
            if (IsNativeInteger(source))
            {
                var targetSpecial = ScalarSpecialType(target);
                return source.SpecialType == SpecialType.System_IntPtr
                    ? targetSpecial != SpecialType.System_Int64
                    : targetSpecial != SpecialType.System_UInt64;
            }
            var sourceSpecial = ScalarSpecialType(source);
            return target.SpecialType == SpecialType.System_IntPtr
                ? sourceSpecial is not (SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
                    SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_Int32)
                : sourceSpecial is not (SpecialType.System_Byte or SpecialType.System_UInt16 or
                    SpecialType.System_Char or SpecialType.System_UInt32);
        }
        return target.SpecialType == SpecialType.System_Decimal
            ? source.SpecialType is SpecialType.System_Single or SpecialType.System_Double
            : !IsFloatingPoint(target) && (isChecked || source.SpecialType == SpecialType.System_Decimal);
    }

    internal static bool IsIeeeFloatingPoint(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
    }

    internal static bool IsFloatingBinary(IBinaryOperation binary)
    {
        binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
        return binary is { IsLifted: false, OperatorMethod: null } && IsFloatingPoint(binary.LeftOperand.Type) &&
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
            IsFloatingPoint(unary.Type) && unary.Type!.SpecialType == unary.Operand.Type?.SpecialType;
    }

    internal static bool IsFloatingIncrement(IIncrementOrDecrementOperation increment)
    {
        increment = RepositoryParameterGuard.NotNull(increment, nameof(increment));
        return increment is { IsLifted: false, OperatorMethod: null } && IsFloatingPoint(increment.Type);
    }

    internal static ITypeSymbol? FloatingCompoundType(ICompoundAssignmentOperation compound, bool allowLifted)
    {
        compound = RepositoryParameterGuard.NotNull(compound, nameof(compound));
        var result = compound.IsLifted && allowLifted ? CompilerIdentityBridge.GetNullableUnderlyingType(compound.Type) : compound.Type;
        var target = compound.IsLifted && allowLifted ? CompilerIdentityBridge.GetNullableUnderlyingType(compound.Target.Type) : compound.Target.Type;
        return compound.OperatorMethod == null && IsFloatingPoint(result) && result!.SpecialType == target?.SpecialType &&
            (!compound.IsLifted || IsIeeeFloatingPoint(result) ||
                compound.Target is ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation) &&
            !compound.InConversion.IsUserDefined && !compound.OutConversion.IsUserDefined &&
            compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder
            ? result : null;
    }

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
