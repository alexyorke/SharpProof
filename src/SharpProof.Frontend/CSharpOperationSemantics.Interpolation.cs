namespace SharpProof.Frontend;

// The part kinds of an admitted interpolated string converted to string.
internal enum InterpolationPart
{
    Text,
    String,
    Character,
    Boolean,
    Integer,
    Formatted,
    Reference
}

internal static partial class CSharpOperationSemantics
{
    // An interpolated string whose type is string, with no handler or
    // FormattableString conversion, and whose holes have no alignment or
    // format. Each hole is a string, char, bool, built-in integer, enum,
    // built-in floating-point or decimal, Guid, DateTime, DateTimeOffset or
    // TimeSpan, or a reference of a class, interface, array or delegate type.
    // Default when any part is outside these shapes.
    internal static ImmutableArray<InterpolationPart> InterpolationParts(IInterpolatedStringOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation.Type?.SpecialType != SpecialType.System_String ||
            operation.Parent is IInterpolatedStringHandlerCreationOperation ||
            operation.Parent is IConversionOperation conversion &&
            Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion).IsInterpolatedString)
        { return default; }
        var parts = ImmutableArray.CreateBuilder<InterpolationPart>(operation.Parts.Length);
        foreach (var part in operation.Parts)
        {
            if (part is IInterpolatedStringTextOperation
                {
                    Text: { Type.SpecialType: SpecialType.System_String, ConstantValue: { HasValue: true, Value: string text } }
                } && Utf16WellFormedness.IsWellFormed(text))
            {
                parts.Add(InterpolationPart.Text);
                continue;
            }
            if (part is not IInterpolationOperation { Alignment: null, FormatString: null, Expression.Type: { } type } ||
                HoleKind(type) is not { } kind)
            { return default; }
            parts.Add(kind);
        }
        return parts.MoveToImmutable();
    }

    // The operands of a string-only interpolation, in order: each text part and
    // each hole expression. Default unless every part is text or a string-typed
    // hole, which excludes formatted holes, other hole types, and FormattableString
    // or handler conversions. The compiler lowers such an interpolation to
    // String.Concat over these operands, and splices it, with its holes, into an
    // enclosing `+` chain.
    internal static ImmutableArray<IOperation> StringOnlyInterpolationOperands(IInterpolatedStringOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var parts = InterpolationParts(operation);
        if (parts.IsDefault || !parts.All(static part => part is InterpolationPart.Text or InterpolationPart.String))
        { return default; }
        var operands = ImmutableArray.CreateBuilder<IOperation>(operation.Parts.Length);
        foreach (var part in operation.Parts)
        {
            operands.Add(part is IInterpolationOperation hole ? hole.Expression : ((IInterpolatedStringTextOperation)part).Text);
        }
        return operands.MoveToImmutable();
    }

    private static InterpolationPart? HoleKind(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return InterpolationPart.String;
            case SpecialType.System_Char:
                return InterpolationPart.Character;
            case SpecialType.System_Boolean:
                return InterpolationPart.Boolean;
            case SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
                SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64:
                return InterpolationPart.Integer;
            default:
                break;
        }
        if (IsFormattedValue(type))
        { return InterpolationPart.Formatted; }
        return type is not ITypeParameterSymbol && type.IsReferenceType &&
            type.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Array or TypeKind.Delegate
            ? InterpolationPart.Reference : null;
    }

    // An enum formats through System.Enum's ToString, and the built-in
    // floating-point and decimal types and four System value types through
    // their own parameterless ToString. None of those runs user code. A
    // nullable value is not admitted: its formatting is not modeled.
    private static bool IsFormattedValue(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type.TypeKind == TypeKind.Enum || type.SpecialType is SpecialType.System_Single or SpecialType.System_Double or
            SpecialType.System_Decimal)
        { return true; }
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } &&
            type.Name is "Guid" or "DateTime" or "DateTimeOffset" or "TimeSpan";
    }
}
