namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsDictionaryStateDeclaration(ISymbol symbol)
    { return IsKeyedCollectionStateDeclaration(symbol, map: true); }

    internal static bool IsKeyedCollectionStateDeclaration(ISymbol symbol, bool map)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !(map ? TotalLoweringContext.IsDictionaryReceiverType(method.ContainingType)
                : TotalLoweringContext.IsHashSetReceiverType(method.ContainingType)))
        { return false; }
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        if (method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true, SetMethod: null, Type.SpecialType: SpecialType.System_Int32 })
        { return true; }
        var type = method.ContainingType;
        var parameters = method.Parameters;
        if (parameters.IsEmpty || parameters[0].RefKind != RefKind.None ||
            !SymbolEqualityComparer.Default.Equals(parameters[0].Type, type.TypeArguments[0]))
        { return false; }
        if (!map)
        {
            return parameters.Length == 1 && method.Name is "Add" or "Contains" or "Remove" &&
                (method.ReturnType.SpecialType == SpecialType.System_Boolean || method.Name == "Add" && method.ReturnsVoid && type.TypeKind == TypeKind.Interface);
        }
        if (method.AssociatedSymbol is IPropertySymbol { IsIndexer: true, Parameters.Length: 1, ReturnsByRef: false, ReturnsByRefReadonly: false } item)
        { return SymbolEqualityComparer.Default.Equals(item.Type, type.TypeArguments[1]); }
        return method.Name == "ContainsKey" && parameters.Length == 1 && method.ReturnType.SpecialType == SpecialType.System_Boolean ||
            method.Name == "Add" && method.ReturnsVoid && parameters.Length == 2 && parameters[1].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(parameters[1].Type, type.TypeArguments[1]);
    }

    internal static bool IsDefaultDictionaryStateMember(IMethodSymbol method, ITypeSymbol? knownKey = null, ITypeSymbol? knownValue = null)
    { return IsKeyedCollectionStateMember(method, map: true, knownKey, knownValue); }

    internal static bool IsKeyedCollectionStateMember(IMethodSymbol method, bool map, ITypeSymbol? knownKey = null, ITypeSymbol? knownValue = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var type = method.ContainingType;
        return IsKeyedCollectionStateDeclaration(method, map) &&
            (method.MethodKind == MethodKind.Constructor ||
                method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true } ||
                (map ? IsComparisonIntegerType(knownKey ?? type.TypeArguments[0]) &&
                    (method.MethodKind == MethodKind.Ordinary && !method.ReturnsVoid || IsValueDomain(knownValue ?? type.TypeArguments[1]))
                    : IsHashSetPrimitiveElement(knownKey ?? type.TypeArguments[0])));
    }

    internal static bool IsEmptyDefaultDictionaryCreation(IOperation operation)
    { return IsEmptyDefaultKeyedCreation(operation, map: true); }

    internal static bool IsEmptyDefaultKeyedCreation(IOperation operation, bool map)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return EmptyCreationConstructor(operation) is { } constructor &&
            (map ? IsDefaultDictionaryStateMember(constructor) : IsHashSetStateMember(constructor));
    }
}

internal sealed partial class TotalLoweringContext
{
    internal void TrackDefaultDictionaries(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        TrackFreshCollections(graph, CollectionOriginKind.DefaultMapOrigin);
    }

    internal static bool IsDictionaryReceiverType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsFrameworkKeyedMapType(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Interface, Arity: 2, DeclaringSyntaxReferences.IsEmpty: true } named &&
            CSharpOperationSemantics.IsFrameworkAssembly(named.ContainingAssembly) && !named.GetMembers("ContainsKey").IsEmpty ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Interface, Arity: 1, DeclaringSyntaxReferences.IsEmpty: true } collection &&
            CSharpOperationSemantics.IsFrameworkAssembly(collection.ContainingAssembly) &&
            collection.TypeArguments[0] is INamedTypeSymbol { MetadataName: "KeyValuePair`2", Arity: 2, DeclaringSyntaxReferences.IsEmpty: true } pair &&
            CSharpOperationSemantics.IsFrameworkAssembly(pair.ContainingAssembly);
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
