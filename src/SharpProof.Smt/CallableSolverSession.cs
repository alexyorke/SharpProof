namespace SharpProof.Smt;

// Total scalar solver. Each query activates its own assumption
// subset and goal; inactive body facts cannot alter an entry feasibility check.
internal sealed class CallableSolverSession : ISmtBackend, IDisposable
{
    private readonly IrFactory _factory;
    private readonly IrSmtBackendOptions _options;
    private readonly SmtNativeRunner _runner;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213", Justification = "The native runner drains checks and invokes DisposeOwned before releasing its context.")]
    private readonly Solver _solver;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213", Justification = "The native runner drains checks and invokes DisposeOwned before releasing its context.")]
    private readonly Z3ExpressionOwner _owner = new();
    private readonly BvEncoder _encoder;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213", Justification = "The native runner drains checks and invokes DisposeOwned before releasing its context.")]
    private readonly Symbol _rlimitSymbol;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213", Justification = "The native runner drains checks and invokes DisposeOwned before releasing its context.")]
    private readonly Symbol _ctrlCSymbol;
    private readonly Dictionary<Assumption, (BoolExpr Selector, string Name)> _assumptions = [];
    private readonly Dictionary<VerificationQuery, (BoolExpr Selector, string Name)> _goals = [];
    private readonly Dictionary<VerificationQuery, BoolExpr> _smallReferences = [];
    private readonly Dictionary<VerificationQuery, BoolExpr> _nominalReferences = [];
    private long _consumedResourceCount;
    private int _assertedReferenceFacts;

    public CallableSolverSession(IrFactory factory, IrSmtBackendOptions options)
        : this(factory, options, static () => new Context()) { factory = RepositoryParameterGuard.NotNull(factory, nameof(factory)); options = RepositoryParameterGuard.NotNull(options, nameof(options)); }

    internal CallableSolverSession(IrFactory factory, IrSmtBackendOptions options, Func<Context> createContext)
    {
        _factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        _options = ArgumentNullGuard.NotNull(options, nameof(options));
        _runner = new SmtNativeRunner(ArgumentNullGuard.NotNull(createContext, nameof(createContext)), retireAfterFailure: true, disposeOwned: DisposeOwned);
        try
        {
            _solver = _runner.Context.MkSolver();
            _rlimitSymbol = _runner.Context.MkSymbol("rlimit");
            _ctrlCSymbol = _runner.Context.MkSymbol("ctrl_c");
            _encoder = new BvEncoder(_runner.Context, factory, _owner, concreteOpaqueValueProvider: term => ConcreteOpaqueValueProvider?.Invoke(term));
        }
        catch { _runner.Dispose(); throw; }
    }

    public long ConsumedResourceCount => Interlocked.Read(ref _consumedResourceCount);
    internal Func<IrOpaqueTerm, IrValue?>? ConcreteOpaqueValueProvider { get; init; }

    public Task<BackendCheckResult> CheckAsync(VerificationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(query, nameof(query));
        return _runner.CheckAsync(() => CheckCore(query, cancellationToken), cancellationToken);
    }

    private BackendCheckResult CheckCore(VerificationQuery query, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(query.Factory, _factory))
        {
            return BackendCheckResult.Unknown(BackendFailureReason.UnsupportedEncoding);
        }
        var meter = new SmtQueryResourceMeter(_options.QueryRlimit, cancellationToken);
        try
        {
            _encoder.ValidateQuery(query, meter, cancellationToken);
            var active = new Dictionary<string, int>(query.Assumptions.Length, StringComparer.Ordinal);
            var selectors = new List<BoolExpr>(query.Assumptions.Length + 2);
            for (var index = 0; index < query.Assumptions.Length; index++)
            {
                meter.Consume();
                var assumption = query.Assumptions[index];
                if (!_assumptions.TryGetValue(assumption, out var entry))
                {
                    var predicate = _encoder.EncodeBoolean(assumption.Predicate, meter);
                    var selectorName = "a" + _assumptions.Count.ToString(CultureInfo.InvariantCulture);
                    var selector = _owner.Own(_runner.Context.MkBoolConst(selectorName));
                    _solver.Assert(_owner.Own(_runner.Context.MkImplies(selector, predicate)));
                    entry = (selector, selectorName);
                    _assumptions.Add(assumption, entry);
                }
                if (!active.ContainsKey(entry.Name))
                {
                    active.Add(entry.Name, index);
                    selectors.Add(entry.Selector);
                }
            }
            if (!_goals.TryGetValue(query, out var goalEntry))
            {
                var goal = _encoder.EncodeBoolean(query.Goal.Predicate, meter);
                meter.Consume();
                var goalName = "g" + _goals.Count.ToString(CultureInfo.InvariantCulture);
                var goalSelector = _owner.Own(_runner.Context.MkBoolConst(goalName));
                _solver.Assert(_owner.Own(_runner.Context.MkImplies(goalSelector,
                    _owner.Own(_runner.Context.MkNot(goal)))));
                goalEntry = (goalSelector, goalName);
                _goals.Add(query, goalEntry);
            }
            selectors.Add(goalEntry.Selector);
            var referenceFacts = _encoder.ReferenceFacts;
            while (_assertedReferenceFacts < referenceFacts.Count)
            {
                meter.Consume();
                _solver.Assert(referenceFacts[_assertedReferenceFacts++]);
            }
            var status = Check(selectors, meter);
            if (status == Status.SATISFIABLE && !query.RequireModel)
            {
                return BackendCheckResult.Unknown(BackendFailureReason.Incomplete);
            }
            if (status == Status.SATISFIABLE && SmallReferenceWitnesses(query, meter) is { } smallReferences)
            {
                // Prefer replayable string/array witnesses after the original
                // query is SAT. A failed preference retries the unbounded
                // query, so this bound can never prove a claim.
                selectors.Add(smallReferences);
                status = Check(selectors, meter);
                if (status != Status.SATISFIABLE)
                {
                    selectors.RemoveAt(selectors.Count - 1);
                    status = Check(selectors, meter);
                }
            }
            if (status == Status.SATISFIABLE)
            {
                try
                { return CreateModel(query, meter); }
                catch (UnsupportedIrEncodingException)
                {
                    // Keep already-decodable witnesses unchanged. A rejected
                    // SAT model may get one metered nominal-membership retry;
                    // failure of that preference never becomes a proof.
                    if (NominalReferenceWitnesses(query, meter) is { } nominal)
                    {
                        selectors.Add(nominal);
                        var retry = Check(selectors, meter);
                        if (retry == Status.SATISFIABLE)
                        { return CreateModel(query, meter); }
                        if (retry == Status.UNKNOWN)
                        { return BackendCheckResult.Unknown(SmtNativeUtilities.ClassifyUnknown(_solver.ReasonUnknown)); }
                    }
                    return BackendCheckResult.Unknown(BackendFailureReason.UnsupportedEncoding);
                }
            }
            return status switch
            {
                Status.UNSATISFIABLE => DecodeCore(_solver.UnsatCore, active, goalEntry.Name, meter),
                _ => BackendCheckResult.Unknown(SmtNativeUtilities.ClassifyUnknown(_solver.ReasonUnknown))
            };
        }
        finally
        {
            Interlocked.Exchange(ref _consumedResourceCount,
                checked(Interlocked.Read(ref _consumedResourceCount) + meter.Consumed));
        }
    }

    private Status Check(List<BoolExpr> selectors, SmtQueryResourceMeter meter)
    {
        using var parameters = _runner.Context.MkParams();
        parameters.Add(_rlimitSymbol, meter.GetRemainingBudget());
        // The host owns SIGINT and forwards cancellation through Context.Interrupt().
        parameters.Add(_ctrlCSymbol, false);
        _solver.Parameters = parameters;
        return SmtNativeCheck.Run(_solver, selectors, meter);
    }

    // A model preference for string and array lengths, inactive in proof checks.
    private BoolExpr? SmallReferenceWitnesses(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        if (_smallReferences.TryGetValue(query, out var existing))
        { return existing; }
        var bound = _encoder.SmallReferenceBound(query, meter);
        if (bound == null)
        { return null; }
        var selector = _owner.Own(_runner.Context.MkBoolConst("s" + _smallReferences.Count.ToString(CultureInfo.InvariantCulture)));
        _solver.Assert(_owner.Own(_runner.Context.MkImplies(selector, bound)));
        _smallReferences.Add(query, selector);
        return selector;
    }

    private BoolExpr? NominalReferenceWitnesses(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        if (_nominalReferences.TryGetValue(query, out var existing))
        { return existing; }
        var bound = _encoder.NominalReferenceBound(query, meter);
        if (bound == null)
        { return null; }
        var selector = _owner.Own(_runner.Context.MkBoolConst("n" + _nominalReferences.Count.ToString(CultureInfo.InvariantCulture)));
        _solver.Assert(_owner.Own(_runner.Context.MkImplies(selector, bound)));
        _nominalReferences.Add(query, selector);
        return selector;
    }
    internal static BackendCheckResult DecodeCore<T>(IReadOnlyList<T> core, IReadOnlyDictionary<string, int> active,
        string goal, SmtQueryResourceMeter meter) where T : IDisposable
    {
        active = RepositoryParameterGuard.NotNull(active, nameof(active));
        core = RepositoryParameterGuard.NotNull(core, nameof(core));
        goal = RepositoryParameterGuard.NotNull(goal, nameof(goal));
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        var indices = new HashSet<int>();
        try
        {
            foreach (var expression in core)
            {
                meter.Consume();
                var name = expression.ToString();
                if (name is not null)
                {
                    if (string.Equals(name, goal, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (active.TryGetValue(name, out var index))
                    {
                        indices.Add(index);
                        continue;
                    }
                }
                return BackendCheckResult.Unknown(BackendFailureReason.MalformedResult);
            }
            return BackendCheckResult.Unsatisfiable(indices.OrderBy(static index => index));
        }
        finally
        {
            foreach (var expression in core)
            {
                expression.Dispose();
            }
        }
    }

    private BackendCheckResult CreateModel(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        using var model = _solver.Model;
        // Z3 reports SAT without a retrievable model only on a malformed backend result.
        var values = model is null ? null : _encoder.DecodeModel(query, model, meter);
        return values == null ? BackendCheckResult.Unknown(BackendFailureReason.MalformedResult)
            : BackendCheckResult.Satisfiable(new BackendModel(values));
    }

    private void DisposeOwned()
    {
        try
        {
            _solver?.Dispose();
        }
        finally
        {
            _rlimitSymbol?.Dispose();
            _ctrlCSymbol?.Dispose();
            _owner.Dispose();
            _encoder?.DisposeReferences();
        }
    }

    public Task DisposeAsync() => _runner.DisposeAsync();

    public void Dispose() => _runner.Dispose();
}
