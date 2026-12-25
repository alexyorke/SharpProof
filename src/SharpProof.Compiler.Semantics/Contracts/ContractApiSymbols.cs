namespace SharpProof.Compiler.Semantics;

internal sealed class ContractApiSymbols(
    ContractClauseSymbols clauses,
    IMethodSymbol result,
    IMethodSymbol old,
    IMethodSymbol? valueAtReturn,
    ContractSelectionInventory selections)
{
    internal IMethodSymbol? ValueAtReturn { get; } = valueAtReturn;
    internal ContractClauseSymbols Clauses { get; } = (clauses ?? throw new System.ArgumentNullException(nameof(clauses)));
    internal IMethodSymbol Result { get; } = (result ?? throw new System.ArgumentNullException(nameof(result)));
    internal IMethodSymbol Old { get; } = (old ?? throw new System.ArgumentNullException(nameof(old)));
    internal ContractSelectionInventory Selections { get; } = (selections ?? throw new System.ArgumentNullException(nameof(selections)));

    private static readonly ConditionalWeakTable<Compilation, StrongBox<ContractApiSymbols?>> s_cache = new();

    internal static ContractApiSymbols? TryCreate(Compilation compilation)
    {
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        return s_cache.GetValue(compilation, static value => new StrongBox<ContractApiSymbols?>(CreateCore(value))).Value;
    }

    private static ContractApiSymbols? CreateCore(Compilation compilation)
    {
        var identity = ContractApiIdentityResolver.ForCompilation(compilation);
        var clauses = identity.Contract is { } contract
            ? new ContractClauseSymbols(contract)
            : null;
        if (clauses == null ||
            identity.Result is not { } result ||
            identity.Old is not { } old)
        {
            return null;
        }

        var selections =
            ContractSelectionInventory.ForCompilation(compilation);

        return new ContractApiSymbols(
            clauses,
            result,
            old,
            identity.ValueAtReturn,
            selections);
    }

    internal bool IsValueAtReturn(IMethodSymbol method)
    {
        ArgumentNullGuard.NotNull(method, nameof(method));
        return ValueAtReturn != null && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, ValueAtReturn);
    }

    internal bool IsResult(IMethodSymbol method)
    {
        ArgumentNullGuard.NotNull(method, nameof(method));
        return SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, Result);
    }

    internal bool IsOld(IMethodSymbol method)
    {
        ArgumentNullGuard.NotNull(method, nameof(method));
        return SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, Old);
    }

}

internal sealed class ContractClauseSymbols(INamedTypeSymbol contractType)
{
    private static readonly ImmutableDictionary<ContractApiClauseRole, ContractClauseClassification> Classifications =
        ImmutableDictionary<ContractApiClauseRole, ContractClauseClassification>.Empty
            .Add(ContractApiClauseRole.Requires, ContractClauseClassification.Requires)
            .Add(ContractApiClauseRole.Ensures, ContractClauseClassification.Ensures)
            .Add(ContractApiClauseRole.Assume, ContractClauseClassification.Assume);

    internal INamedTypeSymbol ContractType { get; } = (contractType ?? throw new System.ArgumentNullException(nameof(contractType)));

    internal static ContractClauseSymbols? TryCreate(Compilation compilation)
    {
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        return ContractApiIdentityResolver.ForCompilation(compilation).Contract
            is { } contract
            ? new(contract)
            : null;
    }

    internal BoundContractKind? GetClauseKind(IMethodSymbol method)
    {
        ArgumentNullGuard.NotNull(method, nameof(method));
        return GetClauseClassification(method)?.Kind;
    }

    internal ContractClauseClassification? GetClauseClassification(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var definition = method.OriginalDefinition;
        if (!SymbolEqualityComparer.Default.Equals(
                definition.ContainingType,
                ContractType) ||
            !definition.IsStatic ||
            definition.Arity != 0 ||
            !definition.ReturnsVoid ||
            definition.Parameters.Length != 1 ||
            definition.Parameters[0].Type.SpecialType !=
                SpecialType.System_Boolean)
        {
            return null;
        }

        return Classifications.TryGetValue(
            ContractApiClauseProjection.GetClauseRole(definition.Name),
            out var classification)
            ? classification
            : null;
    }
}

internal sealed class ContractClauseClassification
{
    internal static readonly ContractClauseClassification Requires = new(BoundContractKind.Requires, 0);
    internal static readonly ContractClauseClassification Ensures = new(BoundContractKind.Ensures, 1);
    internal static readonly ContractClauseClassification Assume = new(BoundContractKind.Assume, 2);

    private ContractClauseClassification(BoundContractKind kind, int ordinalIndex)
    {
        Kind = kind;
        OrdinalIndex = ordinalIndex;
    }

    internal BoundContractKind Kind { get; }
    internal int OrdinalIndex { get; }
}
