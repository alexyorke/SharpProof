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
    private Solver? _linearSolver;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213", Justification = "The native runner drains checks and invokes DisposeOwned before releasing its context.")]
    private Solver? _bitVectorSolver;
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
    private readonly Dictionary<string, ImmutableArray<int>> _proofs = new(StringComparer.Ordinal);
    internal int ProofCacheHits { get; private set; }
    internal int LinearChecks { get; private set; }
    internal int BitVectorChecks { get; private set; }
    internal bool NormalizeQueries { get; init; } = true;
    internal bool CacheProofs { get; init; } = true;
    internal IScalarProofCache? SharedProofs { get; init; }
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
            // The normalizer rejects opaque terms, so the worker's provider
            // cannot affect a scalar key even when a provider is installed.
            var normalized = NormalizeQueries ? ScalarQueryNormalizer.Normalize(query, meter) : null;
            if (normalized is { } cached && TryReadProof(cached.Key, cached.Order.Length, out var core))
            {
                // The cache stores canonical positions, never a previous caller's
                // evidence indices or source locations.
                ProofCacheHits++;
                return BackendCheckResult.Unsatisfiable(core.Select(position => cached.Order[position]).OrderBy(static index => index));
            }
            if (normalized is { EntailingIndex: { } witnessIndex })
            {
                meter.Consume();
                var direct = BackendCheckResult.Unsatisfiable([witnessIndex]);
                RememberProof(normalized.Value.Key, normalized.Value.Order, direct);
                return direct;
            }
            if (normalized is { } scalar && query.ModelVariables.Any(variable =>
                _factory.GetTypeInfo(_factory.GetVariableInfo(variable).Type).Kind == IrTypeKind.Integer) &&
                CheckScalar(query, scalar.Order, meter) is { } linear)
            {
                RememberProof(scalar.Key, scalar.Order, linear);
                return linear;
            }
            var active = new Dictionary<string, int>(query.Assumptions.Length, StringComparer.Ordinal);
            var selectors = new List<BoolExpr>(query.Assumptions.Length + 2);
            for (var position = 0; position < query.Assumptions.Length; position++)
            {
                meter.Consume();
                var index = normalized?.Order[position] ?? position;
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
                        return DecodeNonSat(retry, _solver, active, null, meter);
                    }
                    return BackendCheckResult.Unknown(BackendFailureReason.UnsupportedEncoding);
                }
            }
            var result = DecodeNonSat(status, _solver, active, goalEntry.Name, meter);
            if (normalized is { } proof)
            { RememberProof(proof.Key, proof.Order, result); }
            return result;
        }
        finally
        {
            Interlocked.Exchange(ref _consumedResourceCount,
                checked(Interlocked.Read(ref _consumedResourceCount) + meter.Consumed));
        }
    }

    private bool TryReadProof(string key, int assumptionCount, out ImmutableArray<int> positions)
    {
        key = ArgumentNullGuard.NotNull(key, nameof(key));
        RepositoryParameterGuard.ThrowIfInvalid(assumptionCount < 0, nameof(assumptionCount));
        if (_proofs.TryGetValue(key, out positions))
        { return true; }
        if (!CacheProofs || SharedProofs is null)
        { return false; }
        positions = SharedProofs.Read(key);
        if (positions.IsDefault || positions.Length > assumptionCount ||
            positions.Any(position => position < 0 || position >= assumptionCount) ||
            positions.Distinct().Count() != positions.Length)
        { return false; }
        if (_proofs.Count < 512)
        { _proofs.Add(key, positions); }
        return true;
    }

    private void RememberProof(string key, int[] order, BackendCheckResult result)
    {
        key = ArgumentNullGuard.NotNull(key, nameof(key));
        order = ArgumentNullGuard.NotNull(order, nameof(order));
        result = ArgumentNullGuard.NotNull(result, nameof(result));
        if (!CacheProofs || result.Status != BackendCheckStatus.Unsatisfiable || _proofs.Count >= 512)
        { return; }
        var positions = ImmutableArray.CreateBuilder<int>(result.UnsatCore.Length);
        foreach (var index in result.UnsatCore)
        { positions.Add(Array.IndexOf(order, index)); }
        var core = positions.MoveToImmutable();
        _proofs.Add(key, core);
        SharedProofs?.Remember(key, core);
    }

    private BackendCheckResult? CheckScalar(VerificationQuery query, int[] order, SmtQueryResourceMeter meter)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        order = ArgumentNullGuard.NotNull(order, nameof(order));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        if (query.ModelVariables.Length > 1 && order.Length > 0)
        {
            var relevant = ReachableAssumptions(query, order, meter);
            if (relevant.Length < order.Length &&
                CheckIsolated(query, relevant, meter, proofOnly: true) is { Status: BackendCheckStatus.Unsatisfiable } proof)
            { return proof; }
        }
        // A satisfiable slice is not a counterexample. Independent facts
        // can be contradictory or constrain the replay model.
        return CheckIsolated(query, order, meter, proofOnly: false);
    }

    private static int[] ReachableAssumptions(VerificationQuery query, int[] order, SmtQueryResourceMeter meter)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        order = ArgumentNullGuard.NotNull(order, nameof(order));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        var variables = IrTraversal.CollectVariables(query.Goal.Predicate).ToBuilder();
        var dependencies = order.Select(index => IrTraversal.CollectVariables(query.Assumptions[index].Predicate)).ToArray();
        var included = new bool[order.Length];
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < order.Length; i++)
            {
                meter.PollCancellation();
                if (included[i] || !variables.Overlaps(dependencies[i]))
                { continue; }
                included[i] = true;
                variables.UnionWith(dependencies[i]);
                changed = true;
            }
        }
        return order.Where((_, position) => included[position]).ToArray();
    }

    private BackendCheckResult CheckIsolated(VerificationQuery query, int[] order, SmtQueryResourceMeter meter, bool proofOnly)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        order = ArgumentNullGuard.NotNull(order, nameof(order));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        using var owner = new Z3ExpressionOwner();
        var context = _runner.Context;
        var encoder = new LinearQueryEncoder(context, _factory, owner, meter);
        var goal = encoder.Predicate(query.Goal.Predicate);
        var predicates = new BoolExpr[order.Length];
        for (var i = 0; i < predicates.Length && goal is not null; i++)
        {
            if (encoder.Predicate(query.Assumptions[order[i]].Predicate) is not { } predicate)
            { goal = null; break; }
            predicates[i] = predicate;
        }
        // Only the normalizer's closed scalar subset reaches this point.
        // Re-encode the entire slice in BV when one operator requires it,
        // keeping all shared variables in a single theory.
        var linear = goal is not null;
        if (!linear)
        {
            goal = _encoder.EncodeBoolean(query.Goal.Predicate, meter);
            for (var i = 0; i < predicates.Length; i++)
            { predicates[i] = _encoder.EncodeBoolean(query.Assumptions[order[i]].Predicate, meter); }
        }
        var solver = linear ? _linearSolver ??= context.MkSolver("QF_LIA") :
            _bitVectorSolver ??= context.MkSolver("QF_BV");
        solver.Push();
        try
        {
            if (linear)
            {
                LinearChecks++;
                solver.Assert(encoder.Bounds.ToArray());
            }
            else
            { BitVectorChecks++; }
            solver.Assert(owner.Own(context.MkNot(goal)));
            var active = new Dictionary<string, int>(order.Length, StringComparer.Ordinal);
            var selectors = new List<BoolExpr>(order.Length);
            for (var i = 0; i < predicates.Length; i++)
            {
                meter.Consume();
                var name = "a" + i.ToString(CultureInfo.InvariantCulture);
                var selector = owner.Own(context.MkBoolConst(name));
                solver.Assert(owner.Own(context.MkImplies(selector, predicates[i])));
                active.Add(name, order[i]);
                selectors.Add(selector);
            }
            var status = Check(solver, selectors, meter);
            if (status != Status.SATISFIABLE)
            { return DecodeNonSat(status, solver, active, "goal", meter); }
            if (proofOnly || !query.RequireModel)
            { return BackendCheckResult.Unknown(BackendFailureReason.Incomplete); }
            using var model = solver.Model;
            var original = DecodeModel(query, model, meter, linear ? encoder : null);
            if (!linear)
            { return original; }
            if (encoder.SmallWitness(query, original) is not { } preference)
            { return original; }
            // This is only a model preference. An unsatisfiable restricted
            // query must never turn into a proof of the unrestricted goal.
            selectors.Add(preference);
            if (Check(solver, selectors, meter) != Status.SATISFIABLE)
            { return original; }
            using var smaller = solver.Model;
            return smaller is null ? original : encoder.Decode(query, smaller);
        }
        finally
        {
            solver.Pop();
        }
    }

    private Status Check(List<BoolExpr> selectors, SmtQueryResourceMeter meter)
    {
        return Check(_solver, selectors, meter);
    }

    private Status Check(Solver solver, List<BoolExpr> selectors, SmtQueryResourceMeter meter)
    {
        using var parameters = _runner.Context.MkParams();
        parameters.Add(_rlimitSymbol, meter.GetRemainingBudget());
        // The host owns SIGINT and forwards cancellation through Context.Interrupt().
        parameters.Add(_ctrlCSymbol, false);
        solver.Parameters = parameters;
        return SmtNativeCheck.Run(solver, selectors, meter);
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

    // A missing goal selector denotes a witness preference. A failed
    // preference cannot establish that the original goal holds.
    internal static BackendCheckResult DecodeNonSat(Status status, Solver solver, IReadOnlyDictionary<string, int> active,
        string? goal, SmtQueryResourceMeter meter)
    {
        solver = ArgumentNullGuard.NotNull(solver, nameof(solver));
        active = ArgumentNullGuard.NotNull(active, nameof(active));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        if (status != Status.UNSATISFIABLE)
        { return BackendCheckResult.Unknown(SmtNativeUtilities.ClassifyUnknown(solver.ReasonUnknown)); }
        if (goal is null)
        { return BackendCheckResult.Unknown(BackendFailureReason.UnsupportedEncoding); }
        return DecodeCore(solver.UnsatCore, active, goal, meter);
    }

    private BackendCheckResult CreateModel(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        using var model = _solver.Model;
        return DecodeModel(query, model, meter, null);
    }

    internal BackendCheckResult DecodeModel(VerificationQuery query, Model? model, SmtQueryResourceMeter meter, LinearQueryEncoder? linear)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        if (model is null)
        { return BackendCheckResult.Unknown(BackendFailureReason.MalformedResult); }
        return linear?.Decode(query, model) ?? BackendCheckResult.Satisfiable(new BackendModel(_encoder.DecodeModel(query, model, meter)));
    }

    private void DisposeOwned()
    {
        try
        {
            _solver?.Dispose();
            _linearSolver?.Dispose();
            _bitVectorSolver?.Dispose();
        }
        finally
        {
            _rlimitSymbol?.Dispose();
            _ctrlCSymbol?.Dispose();
            _owner.Dispose();
            _encoder?.DisposeReferences();
        }
    }

    public void Dispose()
    {
        _runner.Dispose();
    }
}
