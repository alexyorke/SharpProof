namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsListStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || !IsFrameworkCollectionMember(method) ||
            method.ContainingType is not { TypeArguments.Length: 1 } type)
        { return false; }
        var isConcrete = IsFrameworkSequenceType(type);
        var isListInterface = IsFrameworkGenericInterface(type, "IList`1", 1);
        var isCollectionInterface = IsFrameworkGenericInterface(type, "ICollection`1", 1);
        if (!isConcrete && !isListInterface && !isCollectionInterface)
        { return false; }
        var element = type.TypeArguments[0];
        if (symbol is IPropertySymbol property)
        {
            return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32 ||
                (isConcrete || isListInterface) && property.IsIndexer && property.Parameters.Length == 1 &&
                property.Parameters[0].RefKind == RefKind.None && property.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
                SymbolEqualityComparer.Default.Equals(property.Type, element);
        }
        if (method.MethodKind == MethodKind.Constructor)
        { return isConcrete && method.Parameters.IsEmpty; }
        if (method.AssociatedSymbol is IPropertySymbol associated)
        { return IsListStateDeclaration(associated); }
        return method.Name == "Add" && method.ReturnsVoid && method.Parameters.Length == 1 &&
                method.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, element) ||
            (isConcrete || isListInterface) && method.Name == "Insert" && method.ReturnsVoid && method.Parameters.Length == 2 &&
                method.Parameters[0].RefKind == RefKind.None && method.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
                method.Parameters[1].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, element) ||
            isConcrete && method.Name == "GetRange" && method.Parameters.Length == 2 &&
                method.Parameters[0].RefKind == RefKind.None && method.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
                method.Parameters[1].RefKind == RefKind.None && method.Parameters[1].Type.SpecialType == SpecialType.System_Int32 &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, type);
    }

    internal static bool IsListStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsListStateDeclaration(method.AssociatedSymbol ?? method) && !method.IsStatic &&
            method.ContainingType is { TypeArguments.Length: 1 } type &&
            (method.MethodKind == MethodKind.Constructor || method.AssociatedSymbol is IPropertySymbol { Name: "Count" } ||
                IsValueDomain(knownElement ?? type.TypeArguments[0]));
    }

    internal static bool IsConcreteListStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsListStateMember(method, knownElement) && !method.IsVirtual && method.MethodKind != MethodKind.Constructor &&
            IsFrameworkSequenceType(method.ContainingType);
    }

    internal static bool IsEmptyListCreation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return EmptyCreationConstructor(operation) is { Parameters.IsEmpty: true } constructor && IsListStateMember(constructor);
    }
}

internal sealed partial class TotalLoweringContext
{
    internal void TrackFreshLists(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        TrackFreshCollections(graph, CollectionOriginKind.ExactSequence);
    }

    internal bool IsExactList(IOperation operation)
    {
        return IsTrackedCollectionOrigin(operation, CollectionOriginKind.ExactSequence,
            static op => CSharpOperationSemantics.IsEmptyListCreation(op) || IsListRangeAllocation(op));
    }

    internal static bool IsListReceiverType(ITypeSymbol? type)
    {
        return IsArrayInterface(type) || CSharpOperationSemantics.IsFrameworkSequenceType(type);
    }

    internal void SpecializeListParameter(IParameterSymbol parameter)
    {
        SpecializeCollectionOriginParameter(CollectionOriginKind.ExactSequence, parameter);
    }

    private static bool IsListRangeAllocation(IOperation operation)
    {
        return operation is IInvocationOperation { TargetMethod: { Name: "GetRange" } method } &&
            CSharpOperationSemantics.IsConcreteListStateMember(method);
    }
}
