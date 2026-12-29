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
        return IsFrameworkGenericInterface(property.ContainingType, "ICollection`1", 1) &&
                property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32 ||
            IsFrameworkGenericInterface(property.ContainingType, "IList`1", 1) &&
                property.IsIndexer && property.Parameters.Length == 1 &&
                property.Parameters[0].RefKind == RefKind.None && property.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
                SymbolEqualityComparer.Default.Equals(property.Type, property.ContainingType.TypeArguments[0]);
    }

    internal static IOperation? ArrayCollectionReceiver(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (!IsArrayCollectionDeclaration(property.Property))
        { return null; }
        var receiver = property.Instance;
        if (receiver is not IConversionOperation
            { OperatorMethod: null, Conversion: { Exists: true, IsReference: true } } conversion)
        { return null; }
        if (conversion.Type is not INamedTypeSymbol target ||
            !IsFrameworkGenericInterface(target, "ICollection`1", 1) && !IsFrameworkGenericInterface(target, "IList`1", 1) ||
            !SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, property.Property.ContainingAssembly))
        { return null; }
        var operand = conversion.Operand;
        return operand.Type is IArrayTypeSymbol { IsSZArray: true } array &&
            IsScalar(array.ElementType) && property.Property.ContainingType.TypeArguments.Length == 1 &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, property.Property.ContainingType.TypeArguments[0])
            ? operand : null;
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
