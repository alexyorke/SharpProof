namespace SharpProof.Frontend;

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

    internal static bool IsShapedHole(IOperation part)
    {
        part = RepositoryParameterGuard.NotNull(part, nameof(part));
        return part is IInterpolationOperation { Alignment: not null } or IInterpolationOperation { FormatString: not null };
    }

    internal static ImmutableArray<IOperation> StringOnlyInterpolationOperands(IInterpolatedStringOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var parts = InterpolationParts(operation);
        if (parts.IsDefault || !parts.All(static part => part is InterpolationPart.Text or InterpolationPart.String) ||
            operation.Parts.Any(IsShapedHole))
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
        if (CompilerIdentityBridge.GetNullableUnderlyingType(type) is { } underlying)
        {
            return HoleKind(underlying) is InterpolationPart.Character or InterpolationPart.Boolean or
                InterpolationPart.Integer or InterpolationPart.Formatted
                ? InterpolationPart.OptionalFormatted : InterpolationPart.Value;
        }
        if (type is INamedTypeSymbol
            {
                ContainingType: null, MetadataName: "ReadOnlySpan`1" or "Span`1", TypeArguments.Length: 1,
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            } span && span.TypeArguments[0].SpecialType == SpecialType.System_Char && IsFrameworkSymbol(span.OriginalDefinition))
        { return InterpolationPart.CharSpan; }
        if (type is not ITypeParameterSymbol && type.IsReferenceType)
        {
            return type.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Array or TypeKind.Delegate
                ? InterpolationPart.Reference : null;
        }
        return type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
            type is { TypeKind: TypeKind.Struct, IsRefLikeType: false } ? InterpolationPart.Value : null;
    }

    private static bool IsFormattedValue(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type.TypeKind == TypeKind.Enum || type.SpecialType is SpecialType.System_Single or SpecialType.System_Double or
            SpecialType.System_Decimal)
        { return true; }
        return type is INamedTypeSymbol
        {
            TypeKind: TypeKind.Struct, ContainingType: null,
            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
            MetadataName: "Guid" or "DateTime" or "DateTimeOffset" or "TimeSpan"
        } && IsFrameworkSymbol(type);
    }
}
