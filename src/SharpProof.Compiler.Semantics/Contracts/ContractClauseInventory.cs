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
            : Clauses.Any(static clause => clause is null ? throw new ArgumentNullException(nameof(clause)) : clause.IsValid);

    private ImmutableArray<ContractIntrinsicViolation> _intrinsicViolations;

    private ImmutableArray<ContractIntrinsicViolation> IntrinsicViolations(ContractIntrinsicValidator validator)
    {
        validator = RepositoryParameterGuard.NotNull(validator, nameof(validator));
        if (_intrinsicViolations.IsDefault)
        {
            var body = ImplementationBody;
            if (Callable.MethodKind == MethodKind.Constructor)
            {
                for (var operation = body; operation != null; operation = operation.Parent)
                {
                    if (operation is IConstructorBodyOperation &&
                        operation.Syntax is ConstructorDeclarationSyntax { Initializer: not null })
                    {
                        body = operation;
                        break;
                    }
                }
            }
            _intrinsicViolations = validator.Validate(Callable, body);
        }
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
