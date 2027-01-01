namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsDictionaryStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !TotalLoweringContext.IsDictionaryReceiverType(method.ContainingType))
        { return false; }
        var type = method.ContainingType;
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        if (method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true, SetMethod: null, Type.SpecialType: SpecialType.System_Int32 })
        { return type.TypeKind == TypeKind.Class; }
        var parameters = method.Parameters;
        if (parameters.IsEmpty || parameters[0].RefKind != RefKind.None ||
            !SymbolEqualityComparer.Default.Equals(parameters[0].Type, type.TypeArguments[0]))
        { return false; }
        if (method.AssociatedSymbol is IPropertySymbol { IsIndexer: true, Parameters.Length: 1, ReturnsByRef: false, ReturnsByRefReadonly: false } item)
        { return SymbolEqualityComparer.Default.Equals(item.Type, type.TypeArguments[1]); }
        return method.Name == "ContainsKey" && parameters.Length == 1 && method.ReturnType.SpecialType == SpecialType.System_Boolean ||
            method.Name == "Add" && method.ReturnsVoid && parameters.Length == 2 && parameters[1].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(parameters[1].Type, type.TypeArguments[1]);
    }

    internal static bool IsDefaultDictionaryStateMember(IMethodSymbol method, ITypeSymbol? knownKey = null, ITypeSymbol? knownValue = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!IsDictionaryStateDeclaration(method))
        { return false; }
        var type = method.ContainingType;
        return method.MethodKind == MethodKind.Constructor || method.Parameters.IsEmpty ||
            IsComparisonIntegerType(knownKey ?? type.TypeArguments[0]) &&
            (method.MethodKind == MethodKind.Ordinary && !method.ReturnsVoid || IsValueDomain(knownValue ?? type.TypeArguments[1]));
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
        return CSharpOperationSemantics.IsFrameworkKeyedMapType(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Interface, Arity: 2, DeclaringSyntaxReferences.IsEmpty: true } named &&
            CSharpOperationSemantics.IsFrameworkAssembly(named.ContainingAssembly) && !named.GetMembers("ContainsKey").IsEmpty;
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
