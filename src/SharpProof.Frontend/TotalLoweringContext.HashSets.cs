namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsHashSetStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            !TotalLoweringContext.IsHashSetReceiverType(method.ContainingType))
        { return false; }
        if (method.AssociatedSymbol is IPropertySymbol property)
        { return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32; }
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        return method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType.TypeArguments[0]) &&
            method.Name is "Add" or "Contains" or "Remove" &&
            (method.ReturnType.SpecialType == SpecialType.System_Boolean ||
                method.Name == "Add" && method.ReturnsVoid && method.ContainingType.TypeKind == TypeKind.Interface);
    }

    internal static bool IsHashSetStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsHashSetStateDeclaration(method) && (!method.IsVirtual || method.ContainingType.TypeKind == TypeKind.Interface) &&
            (method.MethodKind == MethodKind.Constructor || method.AssociatedSymbol is IPropertySymbol ||
                IsHashSetPrimitiveElement(knownElement ?? method.ContainingType.TypeArguments[0]));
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
