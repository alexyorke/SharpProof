namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsHashSetInterfaceStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !IsFrameworkGenericInterface(method.ContainingType, "ICollection`1", 1))
        { return false; }
        var element = method.ContainingType.TypeArguments[0];
        if (symbol is IPropertySymbol property)
        { return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32; }
        if (method.AssociatedSymbol is IPropertySymbol associated)
        { return IsHashSetInterfaceStateDeclaration(associated); }
        return method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, element) &&
            (method.Name == "Add" && method.ReturnsVoid ||
                method.Name is "Contains" or "Remove" && method.ReturnType.SpecialType == SpecialType.System_Boolean);
    }

    internal static bool IsHashSetStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !IsFrameworkSetType(method.ContainingType))
        { return false; }
        var element = method.ContainingType.TypeArguments[0];
        if (symbol is IPropertySymbol property)
        { return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32; }
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        if (method.AssociatedSymbol is IPropertySymbol associated)
        { return IsHashSetStateDeclaration(associated); }
        return method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, element) &&
            method.ReturnType.SpecialType == SpecialType.System_Boolean &&
            method.Name is "Add" or "Contains" or "Remove";
    }

    internal static bool IsHashSetStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var declaration = method.AssociatedSymbol ?? (ISymbol)method;
        var throughInterface = IsHashSetInterfaceStateDeclaration(declaration);
        return (throughInterface || IsHashSetStateDeclaration(declaration)) && !method.IsStatic && (!method.IsVirtual || throughInterface) &&
            method.ContainingType is { TypeArguments.Length: 1 } type &&
            (method.MethodKind == MethodKind.Constructor || method.AssociatedSymbol is IPropertySymbol { Name: "Count" } ||
                IsHashSetPrimitiveElement(knownElement ?? type.TypeArguments[0]));
    }

    internal static bool IsHashSetPrimitiveElement(ITypeSymbol? type)
    { return IsComparisonIntegerType(type) || type?.SpecialType == SpecialType.System_Boolean; }

    internal static bool IsEmptyDefaultHashSetCreation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return EmptyCreationConstructor(operation) is { } constructor && IsHashSetStateMember(constructor);
    }
}

internal sealed partial class TotalLoweringContext
{
    internal static bool IsHashSetReceiverType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsFrameworkSetType(type) ||
            CSharpOperationSemantics.IsFrameworkGenericInterface(type, "ICollection`1", 1);
    }

    internal void SpecializeHashSetOriginParameter(IParameterSymbol parameter)
    {
        SpecializeCollectionOriginParameter(CollectionOriginKind.DefaultSetOrigin, parameter);
    }

    internal void TrackDefaultHashSets(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        TrackFreshCollections(graph, CollectionOriginKind.DefaultSetOrigin);
    }

    internal bool IsDefaultHashSetOrigin(IOperation operation)
    {
        return IsTrackedCollectionOrigin(operation, CollectionOriginKind.DefaultSetOrigin, CSharpOperationSemantics.IsEmptyDefaultHashSetCreation);
    }
}
