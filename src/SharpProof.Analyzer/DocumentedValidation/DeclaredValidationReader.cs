namespace SharpProof.Analyzer;

internal sealed record DeclaredValidation(
    bool NonNull,
    long? Lower,
    long? Upper,
    bool Unknown)
{
    internal static DeclaredValidation None => new(NonNull: false, Lower: null, Upper: null, Unknown: false);

    internal static DeclaredValidation Opaque => new(NonNull: false, Lower: null, Upper: null, Unknown: true);

    internal static DeclaredValidation Between(long? lower, long? upper)
    {
        return new(NonNull: false, Lower: lower, Upper: upper, Unknown: false);
    }

    internal DeclaredValidation And(DeclaredValidation other)
    {
        other = RepositoryParameterGuard.NotNull(other, nameof(other));
        return new(
            NonNull || other.NonNull,
            Tighter(Lower, other.Lower, Math.Max),
            Tighter(Upper, other.Upper, Math.Min),
            Unknown || other.Unknown);
    }

    private static long? Tighter(long? left, long? right, Func<long, long, long> choose)
    {
        return left is { } l && right is { } r ? choose(l, r) : left ?? right;
    }
}

internal static class IntegralDomain
{
    internal static bool TryGet(ITypeSymbol type, out long minimum, out long maximum)
    {
        var special = (type as INamedTypeSymbol)?.EnumUnderlyingType?.SpecialType ?? type.SpecialType;
        (minimum, maximum) = special switch
        {
            SpecialType.System_SByte => (sbyte.MinValue, (long)sbyte.MaxValue),
            SpecialType.System_Byte => (byte.MinValue, (long)byte.MaxValue),
            SpecialType.System_Int16 => (short.MinValue, (long)short.MaxValue),
            SpecialType.System_UInt16 or SpecialType.System_Char => (ushort.MinValue, (long)ushort.MaxValue),
            SpecialType.System_Int32 => (int.MinValue, (long)int.MaxValue),
            SpecialType.System_UInt32 => (uint.MinValue, (long)uint.MaxValue),
            SpecialType.System_Int64 => (long.MinValue, long.MaxValue),
            // Declared bounds are longs, so the ulong upper bound saturates at the largest representable declared bound.
            SpecialType.System_UInt64 => (0L, long.MaxValue),
            _ => (0L, 0L)
        };
        return minimum != 0 || maximum != 0;
    }
}

internal sealed class DeclaredValidationReader
{
    private readonly EffectiveContractSourceResolution _resolution;
    private readonly IMethodSymbol _method;
    private readonly INamedTypeSymbol? _nonNull;
    private readonly INamedTypeSymbol? _positive;
    private readonly INamedTypeSymbol? _inRange;
    private readonly INamedTypeSymbol? _contract;

    internal DeclaredValidationReader(
        Compilation compilation,
        IMethodSymbol method,
        EffectiveContractSourceResolution resolution)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        _method = RepositoryParameterGuard.NotNull(method, nameof(method));
        _resolution = RepositoryParameterGuard.NotNull(resolution, nameof(resolution));
        var attributes = ContractSelectionInventory.ForCompilation(compilation);
        _nonNull = attributes.NonNull;
        _positive = attributes.Positive;
        _inRange = attributes.InRange;
        _contract = ContractApiIdentityResolver.ForCompilation(compilation).Contract;
    }

    internal DeclaredValidation ForParameter(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return Read(
            parameter.GetAttributes(),
            BoundContractKind.Requires,
            operation => IsParameter(operation, parameter),
            parameter.Type);
    }

    internal DeclaredValidation ForReturn()
    {
        return Read(
            _method.GetReturnTypeAttributes(),
            BoundContractKind.Ensures,
            IsResultInvocation,
            _method.ReturnType);
    }

    private DeclaredValidation Read(
        ImmutableArray<AttributeData> attributes,
        BoundContractKind kind,
        Predicate<IOperation> isSubject,
        ITypeSymbol type)
    {
        var facts = DeclaredValidation.None;
        foreach (var attribute in attributes)
        {
            facts = facts.And(ReadAttribute(attribute));
        }

        foreach (var clause in _resolution.Inventory.Clauses)
        {
            if (clause.Placement == ContractClausePlacement.NestedCallable ||
                clause.Kind != kind && clause.Kind != BoundContractKind.Assume)
            {
                continue;
            }

            if (clause.Kind != kind || !clause.IsValid || clause.Invocation.Arguments.FirstOrDefault()?.Value is not { } condition)
            {
                if (Mentions(clause.Invocation, isSubject))
                {
                    facts = facts.And(DeclaredValidation.Opaque);
                }

                continue;
            }

            facts = facts.And(ReadCondition(condition, isSubject, type));
        }

        return facts;
    }

    private DeclaredValidation ReadAttribute(AttributeData attribute)
    {
        var attributeClass = attribute.AttributeClass;
        if (attributeClass is not null && SymbolEqualityComparer.Default.Equals(attributeClass, _nonNull))
        {
            return new(NonNull: true, Lower: null, Upper: null, Unknown: false);
        }

        if (attributeClass is not null && SymbolEqualityComparer.Default.Equals(attributeClass, _positive))
        {
            return new(NonNull: false, Lower: 1, Upper: null, Unknown: false);
        }

        if (attributeClass is not null && SymbolEqualityComparer.Default.Equals(attributeClass, _inRange))
        {
            var arguments = attribute.ConstructorArguments;
            return arguments.Length == 2 &&
                arguments[0].Value is long minimum &&
                arguments[1].Value is long maximum
                ? new(NonNull: false, Lower: minimum, Upper: maximum, Unknown: false)
                : DeclaredValidation.Opaque;
        }

        return DeclaredValidation.None;
    }

    private static DeclaredValidation ReadCondition(
        IOperation condition,
        Predicate<IOperation> isSubject,
        ITypeSymbol type)
    {
        if (!Mentions(condition, isSubject))
        {
            return DeclaredValidation.None;
        }

        if (Strip(condition) is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.And } conjunction)
        {
            return ReadCondition(conjunction.LeftOperand, isSubject, type)
                .And(ReadCondition(conjunction.RightOperand, isSubject, type));
        }

        return RuntimeGuardReader.TryRead(condition, operation => isSubject(operation) ? type : null, out _, out var atom) &&
            RuntimeGuardReader.TypeFits(type, atom)
            ? atom.Negate().Accepted()
            : DeclaredValidation.Opaque;
    }

    internal static BinaryOperatorKind Mirror(BinaryOperatorKind kind)
    {
        return kind switch
        {
            BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
            BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
            BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
            BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
            _ => kind
        };
    }

    internal static bool TryConstant(IOperation operand, out long value)
    {
        var stripped = Strip(operand);
        var constant = stripped.ConstantValue;
        value = 0;
        switch (constant.HasValue ? constant.Value : null)
        {
            case sbyte or byte or short or ushort or int or uint or long or char:
                value = Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
                return true;
            case ulong unsigned when unsigned <= long.MaxValue:
                value = (long)unsigned;
                return true;
            case var enumValue when stripped.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType.SpecialType: not SpecialType.System_UInt64 }:
                value = Convert.ToInt64(enumValue, CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    internal static bool IsNullLiteral(IOperation operand)
    {
        return Strip(operand) is ILiteralOperation literal &&
            (literal.Type is null || literal.ConstantValue is { HasValue: true, Value: null });
    }

    private bool IsResultInvocation(IOperation operation)
    {
        return Strip(operation) is IInvocationOperation invocation &&
            invocation.TargetMethod.Name == "Result" &&
            SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType?.OriginalDefinition, _contract);
    }

    private static bool IsParameter(IOperation operation, IParameterSymbol parameter)
    {
        return Strip(operation) is IParameterReferenceOperation reference &&
            SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);
    }

    private static bool Mentions(IOperation operation, Predicate<IOperation> isSubject)
    {
        if (isSubject(operation))
        {
            return true;
        }

        foreach (var child in operation.ChildOperations)
        {
            if (Mentions(child, isSubject))
            {
                return true;
            }
        }

        return false;
    }

    internal static IOperation Strip(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        while (operation is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion &&
            conversion.Type?.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double))
        {
            operation = conversion.Operand;
        }

        return operation;
    }
}
