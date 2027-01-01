namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsArrayCollectionDeclaration(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.ReturnsByRef || property.ReturnsByRefReadonly ||
            property.ContainingType.TypeKind != TypeKind.Interface || property.ContainingType.TypeArguments.Length != 1 ||
            property.GetMethod is not { } getter || !IsFrameworkCollectionMember(getter))
        { return false; }
        return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32 ||
            property.IsIndexer && property.Parameters.Length == 1 &&
                property.Parameters[0].RefKind == RefKind.None && property.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
                SymbolEqualityComparer.Default.Equals(property.Type, property.ContainingType.TypeArguments[0]);
    }

    internal static TotalScalarRule ArrayCollectionGuard(IrFactory factory, IrTerm receiver, IrTerm index)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        index = RepositoryParameterGuard.NotNull(index, nameof(index));
        var guard = ElementGuard(factory, receiver, index, null);
        return new(guard.Value, [guard.Throws[0], new(IrExceptionKind.ArgumentOutOfRange, guard.Throws[1].Condition)], guard.Classification);
    }
}
