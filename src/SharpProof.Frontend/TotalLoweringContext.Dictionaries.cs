namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsDictionaryStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !IsFrameworkKeyedMapType(method.ContainingType))
        { return false; }
        var type = method.ContainingType;
        var key = type.TypeArguments[0];
        var value = type.TypeArguments[1];
        if (symbol is IPropertySymbol property)
        {
            return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32 ||
                property.IsIndexer && property.Parameters.Length == 1 && property.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(property.Parameters[0].Type, key) &&
                SymbolEqualityComparer.Default.Equals(property.Type, value);
        }
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        if (method.AssociatedSymbol is IPropertySymbol associated)
        { return IsDictionaryStateDeclaration(associated); }
        return method.Name == "Add" && method.ReturnsVoid && method.Parameters.Length == 2 &&
                method.Parameters[0].RefKind == RefKind.None && method.Parameters[1].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, key) &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, value) ||
            method.Name == "ContainsKey" && method.ReturnType.SpecialType == SpecialType.System_Boolean &&
                method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, key);
    }

    internal static bool IsDefaultDictionaryStateMember(IMethodSymbol method, ITypeSymbol? knownKey = null, ITypeSymbol? knownValue = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsDictionaryStateDeclaration(method.AssociatedSymbol ?? method) && !method.IsStatic &&
            method.ContainingType is { TypeArguments.Length: 2 } type &&
            (IsComparisonIntegerType(knownKey ?? type.TypeArguments[0]) || method.MethodKind == MethodKind.Constructor ||
                method.AssociatedSymbol is IPropertySymbol { Name: "Count" }) &&
            (method.MethodKind == MethodKind.Constructor || method.Name == "ContainsKey" ||
                method.AssociatedSymbol is IPropertySymbol { Name: "Count" } ||
                IsValueDomain(knownValue ?? type.TypeArguments[1]));
    }

    internal static bool IsEmptyDefaultDictionaryCreation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return EmptyCreationConstructor(operation) is { } constructor && IsDefaultDictionaryStateMember(constructor);
    }
}

internal sealed partial class TotalLoweringContext
{
    internal void TrackDefaultDictionaries(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        TrackFreshCollections(graph, CollectionOriginKind.DefaultMap);
        TrackFreshCollections(graph, CollectionOriginKind.DefaultMapOrigin);
    }

    internal bool IsDefaultDictionary(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation) ||
            IsTrackedCollection(operation, CollectionOriginKind.DefaultMap);
    }

    internal static bool IsDictionaryReceiverType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsFrameworkKeyedMapType(type);
    }

    internal void SpecializeDictionaryOriginParameter(IParameterSymbol parameter)
    {
        SpecializeCollectionOriginParameter(CollectionOriginKind.DefaultMapOrigin, parameter);
    }

    internal bool IsDefaultDictionaryOrigin(IOperation operation)
    {
        return IsTrackedCollectionOrigin(operation, CollectionOriginKind.DefaultMapOrigin, CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation);
    }
}
