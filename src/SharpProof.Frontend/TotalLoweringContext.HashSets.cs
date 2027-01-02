namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsHashSetStateDeclaration(ISymbol symbol)
    { return IsKeyedCollectionStateDeclaration(symbol, map: false); }

    internal static bool IsHashSetStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    { return IsKeyedCollectionStateMember(method, map: false, knownElement); }

    internal static bool IsHashSetPrimitiveElement(ITypeSymbol? type)
    { return IsComparisonIntegerType(type) || type?.SpecialType == SpecialType.System_Boolean; }

    internal static bool IsEmptyDefaultHashSetCreation(IOperation operation)
    { return IsEmptyDefaultKeyedCreation(operation, map: false); }
}

internal sealed partial class TotalLoweringContext
{
    internal static bool IsHashSetReceiverType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsFrameworkSetType(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Interface, Arity: 1 } named &&
            CSharpOperationSemantics.IsFrameworkAssembly(named.ContainingAssembly) &&
            CSharpOperationSemantics.ImplementsFrameworkGenericInterface(named, "IEnumerable`1", 1) &&
            (CSharpOperationSemantics.HasDirectInt32CountProperty(named) ||
                named.AllInterfaces.Any(CSharpOperationSemantics.HasDirectInt32CountProperty));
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
