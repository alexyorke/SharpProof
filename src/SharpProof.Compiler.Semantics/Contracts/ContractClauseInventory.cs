namespace SharpProof.Compiler.Semantics;

internal enum ContractClausePlacement
{
    ValidPrologue,
    Conditional,
    NestedCallable,
    Unreachable,
    Late,
    Misplaced
}

internal sealed partial class ContractClauseOccurrence
{
    public Location Location => Invocation.Syntax.GetLocation();
    public bool IsValid => Placement == ContractClausePlacement.ValidPrologue;
}

internal sealed partial class ContractClauseInventory
{
    private readonly int _hasValidClause;

    internal bool HasValidClause =>
        _hasValidClause >= 0
            ? _hasValidClause != 0
            // The deferred validation failure: a null entry is reported here.
            : Clauses.Any(static clause => clause is null ? throw new ArgumentNullException(nameof(clause)) : clause.IsValid);

    private ImmutableArray<ContractIntrinsicViolation> _intrinsicViolations;

    // The misused contract intrinsics of the callable's own body. Every inlined
    // call asks for them, and they follow from the body alone.
    private ImmutableArray<ContractIntrinsicViolation> IntrinsicViolations(ContractIntrinsicValidator validator)
    {
        validator = RepositoryParameterGuard.NotNull(validator, nameof(validator));
        if (_intrinsicViolations.IsDefault)
        { _intrinsicViolations = validator.Validate(Callable, ImplementationBody); }
        return _intrinsicViolations;
    }

    internal ContractBindingFailure IntrinsicFailure(ContractIntrinsicValidator validator, bool requiresOnly)
    {
        validator = RepositoryParameterGuard.NotNull(validator, nameof(validator));
        foreach (var violation in IntrinsicViolations(validator))
        {
            if (!requiresOnly || violation.EnclosingClauseKind == BoundContractKind.Requires)
            { return violation.Failure; }
        }
        return ContractBindingFailure.None;
    }

    private static int ComputeHasValidClause(
        ImmutableArray<ContractClauseOccurrence> clauses)
    {
        foreach (var clause in clauses)
        {
            if (clause is null)
            {
                return -1;
            }
            if (clause.IsValid)
            {
                return 1;
            }
        }
        return 0;
    }

    public bool HasPlacementErrors =>
        Clauses.Any(static clause =>
            clause.Placement is not (
                ContractClausePlacement.ValidPrologue or
                ContractClausePlacement.NestedCallable));
}
