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
    OptionalFormatted,
    CharSpan,
    Reference,
    Value
}

internal static partial class CSharpOperationSemantics
{
    // An interpolated string whose type is string, with no handler or
    // FormattableString conversion. Each hole is a string, char, bool,
    // built-in integer, enum, built-in floating-point or decimal, Guid,
    // DateTime, DateTimeOffset or TimeSpan, a nullable of one of those, a
    // reference of a class, interface, array or delegate type, or another
    // value of a struct or type-parameter type that is not ref-like, or a
    // ReadOnlySpan<char>. Default when any part is outside these shapes.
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
            if (part is not IInterpolationOperation hole || InterpolationValue(hole).Type is not { } type ||
                HoleKind(type) is not { } kind)
            { return default; }
            parts.Add(kind);
        }
        return parts.MoveToImmutable();
    }

    // A single unformatted (dynamic)o hole with an object operand just passes
    // that object to the formatter. The identity conversion invokes no binder.
    internal static IOperation InterpolationValue(IInterpolationOperation hole)
    {
        hole = RepositoryParameterGuard.NotNull(hole, nameof(hole));
        return hole is
        {
            Alignment: null, FormatString: null, Parent: IInterpolatedStringOperation { Parts.Length: 1 },
            Expression: IConversionOperation
            {
                IsImplicit: false, IsTryCast: false, OperatorMethod: null, Conversion.IsIdentity: true,
                Type.TypeKind: TypeKind.Dynamic, Operand.Type.SpecialType: SpecialType.System_Object
            } conversion
        } ? conversion.Operand : hole.Expression;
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
        if (parts.IsDefault || !parts.All(static part => part is InterpolationPart.Text or InterpolationPart.String) ||
            operation.Parts.Any(static part => part is IInterpolationOperation { Alignment: not null } or IInterpolationOperation { FormatString: not null }))
        { return default; }
        var operands = ImmutableArray.CreateBuilder<IOperation>(operation.Parts.Length);
        foreach (var part in operation.Parts)
        {
            operands.Add(part is IInterpolationOperation hole ? hole.Expression : ((IInterpolatedStringTextOperation)part).Text);
        }
        return operands.MoveToImmutable();
    }

    internal static InterpolationPart? HoleKind(ITypeSymbol type)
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
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
        {
            return HoleKind(nullable.TypeArguments[0]) is InterpolationPart.Character or InterpolationPart.Boolean or
                InterpolationPart.Integer or InterpolationPart.Formatted
                ? InterpolationPart.OptionalFormatted : InterpolationPart.Value;
        }
        if (type is INamedTypeSymbol
            {
                ContainingType: null, MetadataName: "ReadOnlySpan`1", TypeArguments.Length: 1,
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            } span && span.TypeArguments[0].SpecialType == SpecialType.System_Char && IsFrameworkSymbol(span.OriginalDefinition))
        { return InterpolationPart.CharSpan; }
        if (type is not ITypeParameterSymbol && type.IsReferenceType)
        {
            return type.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Array or TypeKind.Delegate
                ? InterpolationPart.Reference : null;
        }
        // The handler boxes a struct or a type-parameter value, so formatting
        // runs on a copy: the type's own ToString, IFormattable or
        // ISpanFormattable, which is user code.
        return type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
            type is { TypeKind: TypeKind.Struct, IsRefLikeType: false } ? InterpolationPart.Value : null;
    }

    // An enum formats through System.Enum's ToString, and the built-in
    // floating-point and decimal types and four System value types through
    // their own parameterless ToString. None of those runs user code.
    private static bool IsFormattedValue(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type.TypeKind == TypeKind.Enum || type.SpecialType is SpecialType.System_Single or SpecialType.System_Double or
            SpecialType.System_Decimal)
        { return true; }
        // User-defined structs in System can have the same names and run arbitrary code when formatted.
        return type is INamedTypeSymbol
        {
            TypeKind: TypeKind.Struct, ContainingType: null,
            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
            MetadataName: "Guid" or "DateTime" or "DateTimeOffset" or "TimeSpan"
        } && IsFrameworkSymbol(type);
    }
}
