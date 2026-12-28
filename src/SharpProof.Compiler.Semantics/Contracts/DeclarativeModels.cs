namespace SharpProof.Compiler.Semantics;

internal sealed partial class ContractClauseOccurrence
{
    internal ContractClauseOccurrence(
        BoundContractKind kind,
        ContractClausePlacement placement,
        int ordinal,
        int sourceOrdinal,
        IInvocationOperation invocation
    )
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        Kind = kind;
        Placement = placement;
        Ordinal = ordinal;
        SourceOrdinal = sourceOrdinal;
        Invocation = invocation;
    }
    public BoundContractKind Kind { get; }
    public ContractClausePlacement Placement { get; }
    public int Ordinal { get; }
    public int SourceOrdinal { get; }
    public IInvocationOperation Invocation { get; }
}

internal sealed partial class ContractClauseInventory
{
    internal ContractClauseInventory(
        IMethodSymbol callable,
        bool contractApiAvailable,
        bool hasRejectedContractApiUsage,
        IOperation? implementationBody,
        ImmutableArray<ContractClauseOccurrence> clauses
    )
    {
        callable = RepositoryParameterGuard.NotNull(callable, nameof(callable));
        RepositoryParameterGuard.RequireInitialized(clauses.IsDefault, nameof(clauses), "Array must be initialized.");
        Callable = callable;
        ContractApiAvailable = contractApiAvailable;
        HasRejectedContractApiUsage = hasRejectedContractApiUsage;
        _implementationBody = implementationBody;
        Clauses = clauses;
        _hasValidClause = ComputeHasValidClause(clauses);
    }

    // A clause-free body is bound only when its operation is first read.
    internal ContractClauseInventory(
        IMethodSymbol callable,
        bool contractApiAvailable,
        Lazy<IOperation?> implementationBody,
        bool /* SPINT001: all values valid - indicates whether the body names any contract intrinsic */ hasIntrinsicTokens = true,
        bool /* SPINT001: all values valid - indicates whether the body is a directly owned block syntax */ hasOwnedBlockBody = false,
        Compilation? compilation = null
    )
        : this(callable, contractApiAvailable, hasRejectedContractApiUsage: false, implementationBody: null, clauses: [])
    {
        callable = RepositoryParameterGuard.NotNull(callable, nameof(callable));
        _lazyImplementationBody = RepositoryParameterGuard.NotNull(implementationBody, nameof(implementationBody));
        _hasOwnedBlockBody = hasOwnedBlockBody;
        _compilation = compilation;
        if (!hasIntrinsicTokens)
        {
            _intrinsicViolations = [];
        }
    }

    private readonly IOperation? _implementationBody;
    private readonly Lazy<IOperation?>? _lazyImplementationBody;
    private readonly bool _hasOwnedBlockBody;
    private readonly Compilation? _compilation;
    public IMethodSymbol Callable { get; }
    public bool ContractApiAvailable { get; }
    public bool HasRejectedContractApiUsage { get; }
    public IOperation? ImplementationBody => _lazyImplementationBody is { } lazy ? lazy.Value : _implementationBody;
    public ImmutableArray<ContractClauseOccurrence> Clauses { get; }

    internal bool HasFastEmptyOwnedBody(IMethodSymbol target, out Compilation? compilation)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        if (_hasOwnedBlockBody && _compilation != null &&
            !_intrinsicViolations.IsDefault && _intrinsicViolations.IsEmpty &&
            SymbolEqualityComparer.Default.Equals(Callable, target))
        {
            compilation = _compilation;
            return true;
        }
        compilation = null;
        return false;
    }
}

internal sealed partial class ContractBindingResult
{
    private ContractBindingResult(BoundMethodContracts? contracts, ContractBindingFailure failure)
    {
        Contracts = contracts;
        Failure = failure;
    }
    public BoundMethodContracts? Contracts { get; }
    public ContractBindingFailure Failure { get; }
}
