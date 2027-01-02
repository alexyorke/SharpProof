using SharpProof.Dataflow;

namespace SharpProof.Analyzer;

internal sealed record CoreIrAdvisoryState(bool Reachable, ImmutableDictionary<IrVarId, IntervalValue> Values)
{
    internal bool HasGap { get; init; }
    internal ImmutableDictionary<IrVarId, NullnessValue> Nullness { get; init; } = ImmutableDictionary<IrVarId, NullnessValue>.Empty;
    internal ImmutableDictionary<IrVarId, SequenceCardinalityValue> Cardinality { get; init; } = ImmutableDictionary<IrVarId, SequenceCardinalityValue>.Empty;
    internal ImmutableDictionary<IrVarId, IrTerm> Origins { get; init; } = ImmutableDictionary<IrVarId, IrTerm>.Empty;
    public ImmutableDictionary<IrVarId, IntervalValue> Values { get; init; } = Values ?? throw new System.ArgumentNullException(nameof(Values));
}
internal sealed record CoreIrAdvisoryMarkerSnapshot(IrAssignInstruction Marker, IntervalValue Value, bool PrefixHasGap)
{
    public IrAssignInstruction Marker { get; init; } = Marker ?? throw new System.ArgumentNullException(nameof(Marker));
}
internal sealed record CoreIrAdvisoryResult(ImmutableArray<CoreIrAdvisoryState> Inputs, ImmutableArray<CoreIrAdvisoryState> Outputs, ImmutableArray<string> Gaps, int Iterations, bool Accepted = true)
{
    internal ImmutableArray<CoreIrAdvisoryMarkerSnapshot> Markers { get; init; } = [];
    internal bool TryGetOutput(int block, out CoreIrAdvisoryState? state)
    {
        state = null;
        if (!Accepted || block < 0 || block >= Outputs.Length)
        {
            return false;
        }

        state = Outputs[block];
        return true;
    }
    internal CoreIrAdvisoryState RequireOutput(int block)
    {
        if (!TryGetOutput(block, out var state))
        {
            throw new InvalidOperationException("No advisory block state is available.");
        }

        return state ?? throw new InvalidOperationException("No advisory block state is available.");
    }
    public ImmutableArray<CoreIrAdvisoryState> Inputs { get; init; } = Inputs.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Inputs)) : Inputs;
    public ImmutableArray<CoreIrAdvisoryState> Outputs { get; init; } = Outputs.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Outputs)) : Outputs;
    public ImmutableArray<string> Gaps { get; init; } = Gaps.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Gaps)) : Gaps;
}
internal sealed class CoreIrAdvisoryDomain(IrFactory factory, ImmutableArray<IrVarId> variables) : IAbstractDomain<CoreIrAdvisoryState>
{
    private readonly IrFactory _guarded_factory = variables.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(variables)) : factory ?? throw new System.ArgumentNullException(nameof(factory));
    private readonly Lazy<Dictionary<IrVarId, IrTypeKind>> _kinds = new(() => new Dictionary<IrVarId, IrTypeKind>());
    private readonly Lazy<Dictionary<IrVarId, IntervalValue>> _ranges = new(() => new Dictionary<IrVarId, IntervalValue>());
    private IrTypeKind KindOf(IrVarId variable)
    {
        var kinds = _kinds.Value;
        if (kinds.TryGetValue(variable, out var kind))
        { return kind; }
        kind = _guarded_factory.GetTypeInfo(_guarded_factory.GetVariableInfo(variable).Type).Kind;
        kinds.Add(variable, kind);
        return kind;
    }
    internal IntervalValue Range(IrVarId variable)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        var ranges = _ranges.Value;
        if (ranges.TryGetValue(variable, out var range))
        { return range; }
        range = RangeType(_guarded_factory.GetVariableInfo(variable).Type);
        ranges.Add(variable, range);
        return range;
    }

    internal IntervalValue RangeType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return _guarded_factory.GetTypeInfo(type).Kind == IrTypeKind.Boolean ? IntervalValue.Range(0, 1) : CoreIrScalarIntervalTransfer.TryTypeRange(_guarded_factory.GetTypeInfo(type), out var range) ? range : IntervalDomain.Instance.Top;
    }

    internal IntervalValue Get(CoreIrAdvisoryState state, IrVarId variable)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        state = RepositoryParameterGuard.NotNull(state, nameof(state));
        return state.Values.TryGetValue(variable, out var value) ? value : Range(variable);
    }

    internal CoreIrAdvisoryState Set(CoreIrAdvisoryState state, IrVarId variable, IntervalValue value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        state = RepositoryParameterGuard.NotNull(state, nameof(state));
        return value.IsBottom ? Bottom : state with { Values = state.Values.SetItem(variable, value) };
    }

    public CoreIrAdvisoryState Bottom => new(false, ImmutableDictionary<IrVarId, IntervalValue>.Empty);
    public CoreIrAdvisoryState Top => new(true, ImmutableDictionary<IrVarId, IntervalValue>.Empty) { HasGap = true };
    public bool LessThanOrEqual(CoreIrAdvisoryState left, CoreIrAdvisoryState right)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        if (!left.Reachable)
        { return true; }
        if (!right.Reachable || (left.HasGap && !right.HasGap))
        { return false; }
        foreach (var pair in right.Origins)
        {
            if (!left.Origins.TryGetValue(pair.Key, out var origin) || !ReferenceEquals(origin, pair.Value))
            { return false; }
        }
        var skipNullness = left.Nullness.Count == 0 && right.Nullness.Count == 0;
        var skipCardinality = left.Cardinality.Count == 0 && right.Cardinality.Count == 0;
        foreach (var v in variables)
        {
            if (v.IsDefault)
            { throw new System.ArgumentOutOfRangeException(nameof(v)); }
            var hasLeft = left.Values.TryGetValue(v, out var foundLeft);
            var hasRight = right.Values.TryGetValue(v, out var foundRight);
            if (hasLeft || hasRight)
            {
                var leftValue = hasLeft ? foundLeft : Range(v);
                var rightValue = hasRight ? foundRight : Range(v);
                if (!IntervalDomain.Instance.LessThanOrEqual(leftValue, rightValue))
                { return false; }
            }
            else
            {
                _ = Range(v);
            }
            if (!skipNullness)
            {
                var leftNull = left.Nullness.TryGetValue(v, out var foundLeftNull) ? foundLeftNull : NullnessValue.MaybeNull;
                var rightNull = right.Nullness.TryGetValue(v, out var foundRightNull) ? foundRightNull : NullnessValue.MaybeNull;
                if (!NullnessDomain.Instance.LessThanOrEqual(leftNull, rightNull))
                { return false; }
            }
            if (!skipCardinality)
            {
                var leftCard = left.Cardinality.TryGetValue(v, out var foundLeftCard) ? foundLeftCard : SequenceCardinalityDomain.Instance.Top;
                var rightCard = right.Cardinality.TryGetValue(v, out var foundRightCard) ? foundRightCard : SequenceCardinalityDomain.Instance.Top;
                if (!SequenceCardinalityDomain.Instance.LessThanOrEqual(leftCard, rightCard))
                { return false; }
            }
        }
        return true;
    }

    public bool AreEquivalent(CoreIrAdvisoryState left, CoreIrAdvisoryState right)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return LessThanOrEqual(left, right) && LessThanOrEqual(right, left);
    }

    public CoreIrAdvisoryState Join(CoreIrAdvisoryState left, CoreIrAdvisoryState right)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return !left.Reachable ? right : !right.Reachable ? left : Product(new(true, variables.ToImmutableDictionary(v => v.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(v)) : (v), v => v.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(v)) : (IntervalDomain.Instance.Join(Get(left, v), Get(right, v))))), left, right, false);
    }

    public CoreIrAdvisoryState Widen(CoreIrAdvisoryState previous, CoreIrAdvisoryState candidate)
    {
        if (!previous.Reachable)
        {
            return candidate;
        }

        if (!candidate.Reachable)
        {
            return previous;
        }

        return Product(new(true, variables.ToImmutableDictionary(v => v.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(v)) : (v), v => v.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(v)) : (Restrict(IntervalDomain.Instance.Widen(Get(previous, v), Get(candidate, v)), Range(v))))), previous, candidate, true);
    }
    internal static NullnessValue GetNull(CoreIrAdvisoryState state, IrVarId variable)
    { state = RepositoryParameterGuard.NotNull(state, nameof(state)); RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable)); return state.Nullness.TryGetValue(variable, out var value) ? value : NullnessValue.MaybeNull; }
    internal static SequenceCardinalityValue GetCard(CoreIrAdvisoryState state, IrVarId variable)
    { state = RepositoryParameterGuard.NotNull(state, nameof(state)); RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable)); return state.Cardinality.TryGetValue(variable, out var value) ? value : SequenceCardinalityDomain.Instance.Top; }
    internal CoreIrAdvisoryState SetReference(CoreIrAdvisoryState state, IrVarId variable, NullnessValue nullness, SequenceCardinalityValue cardinality)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        state = RepositoryParameterGuard.NotNull(state, nameof(state));
        if (nullness == NullnessValue.Bottom || cardinality.IsBottom)
        {
            return Bottom;
        }

        var kind = KindOf(variable);
        if (kind is IrTypeKind.String or IrTypeKind.Sequence)
        {
            if (nullness == NullnessValue.Null)
            {
                cardinality = SequenceCardinalityDomain.Instance.Empty;
            }

            if (cardinality.Length.LowerBound >= 1)
            {
                nullness = NullnessDomain.Instance.AssumeNonNull(nullness);
            }
        }
        return nullness == NullnessValue.Bottom ? Bottom : state with { Nullness = state.Nullness.SetItem(variable, nullness), Cardinality = state.Cardinality.SetItem(variable, cardinality) };
    }
    private CoreIrAdvisoryState Product(CoreIrAdvisoryState result, CoreIrAdvisoryState left, CoreIrAdvisoryState right, bool widen)
    {
        result = result with
        {
            HasGap = left.HasGap || right.HasGap,
            Origins = left.Origins.Where(pair => right.Origins.TryGetValue(pair.Key, out var origin) && ReferenceEquals(origin, pair.Value))
                .ToImmutableDictionary(pair => pair.Key, pair => pair.Value)
        };
        foreach (var variable in variables)
        {
            var kind = KindOf(variable);
            if (kind is not (IrTypeKind.String or IrTypeKind.Sequence or IrTypeKind.Reference))
            {
                continue;
            }

            var nullness = NullnessDomain.Instance.Join(GetNull(left, variable), GetNull(right, variable));
            var card = widen ? SequenceCardinalityDomain.Instance.Widen(GetCard(left, variable), GetCard(right, variable)) : SequenceCardinalityDomain.Instance.Join(GetCard(left, variable), GetCard(right, variable));
            result = SetReference(result, variable, nullness, card);
        }
        return result;
    }
    internal static IntervalValue Restrict(IntervalValue value, IntervalValue range)
    {
        return IntervalDomain.Instance.AssumeAtMost(IntervalDomain.Instance.AssumeAtLeast(value, range.LowerBound ?? long.MinValue), range.UpperBound ?? long.MaxValue);
    }

    public CoreIrAdvisoryState Havoc(CoreIrAdvisoryState value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value.Reachable ? Top : Bottom;
    }
}
internal sealed class CoreIrAdvisoryInterpreter
{
    private readonly IrProgram _program;
    private readonly IrFactory _factory;
    private readonly CoreIrAdvisoryDomain _domain;
    private readonly ImmutableArray<IrVarId> _variables;
    private readonly HashSet<IrVarId> _variableSet;
    private ImmutableHashSet<string>.Builder _gaps = ImmutableHashSet.CreateBuilder<string>();
    private CancellationToken _token;
    private int _termWorkRemaining;
    private bool _termBudgetExceeded;
    private bool _activeTransferHasGap;
    private ImmutableDictionary<IrInstructionId, IrAssignInstruction>? _markerSites;
    private ImmutableArray<CoreIrAdvisoryMarkerSnapshot>.Builder? _markerSnapshots;
    internal const int DefaultMaximumIterations = 1000;
    internal const int DefaultMaximumTermWork = 65536;
    internal const int DefaultMaximumSyntheticEdges = 8192;

    internal CoreIrAdvisoryInterpreter(IrProgram program, ImmutableArray<IrVarId> variables)
    {
        program = RepositoryParameterGuard.NotNull(program, nameof(program));
        if (variables.IsDefault)
        {
            throw new ArgumentException("Advisory variables must be initialized.", nameof(variables));
        }
        _program = program;
        _factory = program.Factory;
        _domain = new(_factory, variables);
        _variables = variables;
        _variableSet = new HashSet<IrVarId>(variables);
    }
    internal CoreIrAdvisoryResult Run(ImmutableDictionary<IrVarId, IntervalValue> initial,
        int maxIterations = DefaultMaximumIterations, int maximumTermWork = DefaultMaximumTermWork,
        int maximumSyntheticEdges = DefaultMaximumSyntheticEdges, ImmutableArray<IrAssignInstruction> markers = default)
    {
        initial = RepositoryParameterGuard.NotNull(initial, nameof(initial));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(SharpProof.Ir.AnalysisDefaults.OperationTimeoutMinutes));
        return Run(initial, cancellation.Token, maxIterations,
            maximumTermWork, maximumSyntheticEdges, markers);
    }

    internal CoreIrAdvisoryResult Run(ImmutableDictionary<IrVarId, IntervalValue> initial, CancellationToken token, int maxIterations = DefaultMaximumIterations, int maximumTermWork = DefaultMaximumTermWork, int maximumSyntheticEdges = DefaultMaximumSyntheticEdges, ImmutableArray<IrAssignInstruction> markers = default)
    {
        initial = RepositoryParameterGuard.NotNull(initial, nameof(initial));
        _token = token;
        token.ThrowIfCancellationRequested();
        _gaps = ImmutableHashSet.CreateBuilder<string>();
        _markerSites = null;
        _markerSnapshots = null;
        if (_program.Blocks.Length > 4096)
        { return Incomplete("admission/graph budget"); }
        _termWorkRemaining = maximumTermWork;
        _termBudgetExceeded = false;
        if (maximumTermWork < 1 || maximumSyntheticEdges < 0)
        {
            return Incomplete("invalid work budget");
        }

        var instructionCount = 0;
        foreach (var block in _program.Blocks)
        {
            _token.ThrowIfCancellationRequested();
            if (block.Instructions.Length > 4096 - instructionCount)
            {
                return Incomplete("admission/graph budget");
            }

            instructionCount += block.Instructions.Length;
        }
        var reachable = ImmutableHashSet.CreateBuilder<IrBlockId>();
        var pending = ImmutableStack<IrBlockId>.Empty;
        pending = pending.Push(_program.Entry);
        while (!pending.IsEmpty)
        {
            _token.ThrowIfCancellationRequested();
            var current = pending.Peek();
            pending = pending.Pop();
            if (!reachable.Add(current))
            {
                continue;
            }

            switch (_program.GetBlock(current).Terminator)
            {
                case IrGotoInstruction go:
                    pending = pending.Push(go.Target);
                    break;
                case IrBranchInstruction branch:
                    pending = pending.Push(branch.WhenTrue);
                    pending = pending.Push(branch.WhenFalse);
                    break;
                case IrThrowInstruction thrown:
                    pending = pending.Push(thrown.Target);
                    break;
            }
        }
        foreach (var block in _program.Blocks)
        {
            _token.ThrowIfCancellationRequested();
        }
        if (_variables.Length > 4096 || _variables.Distinct().Count() != _variables.Length)
        {
            return Incomplete("variable budget/ownership");
        }

        try
        {
            foreach (var variable in _variables)
            {
                _token.ThrowIfCancellationRequested();
                var info = _factory.GetTypeInfo(_factory.GetVariableInfo(variable).Type);
                if (info.Kind == IrTypeKind.Integer && !CoreIrScalarIntervalTransfer.TryTypeRange(info, out _))
                {
                    return Incomplete("unsupported integer type");
                }
            }
            if (initial.Keys.Any(v => v.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(v)) : (!_variableSet.Contains(v))))
            {
                return Incomplete("initial variable ownership");
            }
            foreach (var pair in initial)
            {
                var variable = pair.Key;
                var value = pair.Value;
                _token.ThrowIfCancellationRequested();
                var kind = _factory.GetTypeInfo(_factory.GetVariableInfo(variable).Type).Kind;
                if (kind is not (IrTypeKind.Integer or IrTypeKind.Boolean) || value.IsBottom ||
                    !IntervalDomain.Instance.LessThanOrEqual(value, _domain.Range(variable)))
                {
                    return Incomplete("invalid initial scalar facts");
                }
            }
        }
        catch (ArgumentException) { return Incomplete("variable ownership"); }
        if (!markers.IsDefaultOrEmpty)
        {
            if (markers.Length > 4096)
            {
                return Incomplete("marker budget");
            }
            var owned = ImmutableDictionaryCapture.Create(_program.Blocks.SelectMany(block => block.Instructions).OfType<IrAssignInstruction>(), assign => assign.Id, assign => assign ?? throw new ArgumentNullException(nameof(assign)));
            var selected = ImmutableDictionary.CreateBuilder<IrInstructionId, IrAssignInstruction>();
            foreach (var marker in markers)
            {
                _token.ThrowIfCancellationRequested();
                if (!owned.TryGetValue(marker.Id, out var original) || !ReferenceEquals(original, marker) ||
                    _factory.GetTypeInfo(marker.Value.Type).Kind != IrTypeKind.Boolean || selected.ContainsKey(marker.Id))
                {
                    return Incomplete("marker ownership");
                }
                selected.Add(marker.Id, marker);
            }
            _markerSites = selected.ToImmutable();
        }
        var ids = ImmutableDictionaryCapture.Create(_program.Blocks.Select((b, i) => b is null ? throw new System.ArgumentNullException(nameof(b)) : ((b.Id, i))), p => p.Id, p => p.i);
        var blocks = ImmutableArray.CreateBuilder<DataflowBlock<CoreIrAdvisoryState>>();
        var edges = ImmutableArray.CreateBuilder<DataflowEdge>();
        foreach (var block in _program.Blocks)
        {
            blocks.Add(new(ids[block.Id], state => { state = RepositoryParameterGuard.NotNull(state, nameof(state)); _token.ThrowIfCancellationRequested(); return Transfer(block, state); }));
        }

        foreach (var block in _program.Blocks)
        {
            _token.ThrowIfCancellationRequested();
            var from = ids[block.Id];
            var last = block.Instructions.Last();
            if (last is IrGotoInstruction go)
            {
                edges.Add(new(from, ids[go.Target]));
            }
            else if (last is IrBranchInstruction branch)
            {
                foreach (var (target, truth) in ImmutableArray.Create((branch.WhenTrue, true), (branch.WhenFalse, false)))
                {
                    _token.ThrowIfCancellationRequested();
                    if (blocks.Count - _program.Blocks.Length >= maximumSyntheticEdges)
                    {
                        return Incomplete("synthetic edge budget");
                    }

                    var edgeId = blocks.Count;
                    blocks.Add(new(edgeId, state => RefineEdge(state, branch.Condition, truth)));
                    edges.Add(new(from, edgeId));
                    edges.Add(new(edgeId, ids[target]));
                }
            }
            else if (last is IrThrowInstruction thrown)
            {
                edges.Add(new(from, ids[thrown.Target]));
            }
        }
        if (!ForwardDataflowAnalysis.TryAnalyze(new DataflowGraph<CoreIrAdvisoryState>(blocks.ToImmutable(), edges.ToImmutable(), ids[_program.Entry]), _domain, new(true, initial), out var result, out var failure, new ForwardDataflowAnalysisOptions(maxIterations: maxIterations)))
        {
            return Incomplete(_termBudgetExceeded ? "aggregate term work budget" : failure == DataflowAnalysisFailure.NonmonotoneTransfer ? "nonmonotone transfer" : "iteration limit");
        }
        if (_markerSites != null)
        {
            _markerSnapshots = ImmutableArray.CreateBuilder<CoreIrAdvisoryMarkerSnapshot>();
            try
            {
                for (var ordinal = 0; ordinal < _program.Blocks.Length; ordinal++)
                {
                    _token.ThrowIfCancellationRequested();
                    _ = Transfer(_program.Blocks[ordinal], result!.InputStates[ordinal]);
                }
            }
            catch (DataflowConvergenceException) when (_termBudgetExceeded)
            {
                _markerSnapshots = null;
                return Incomplete("aggregate term work budget");
            }
        }
        return new(result!.InputStates, result.OutputStates, [.. _gaps.ToImmutable().OrderBy(static gap => gap, StringComparer.Ordinal)], result.Iterations)
        {
            Markers = _markerSnapshots == null ? [] : _markerSnapshots.ToImmutable()
        };
    }
    private CoreIrAdvisoryResult Incomplete(string reason)
    {
        AddGap(reason);
        return new([], [], [.. _gaps.ToImmutable().OrderBy(static gap => gap, StringComparer.Ordinal)], 0, Accepted: false);
    }
    private void AddGap(string reason)
    {
        _gaps.Add(reason);
        _activeTransferHasGap = true;
    }
    private CoreIrAdvisoryState RefineEdge(CoreIrAdvisoryState state, IrTerm condition, bool truth)
    {
        _activeTransferHasGap = state.HasGap;
        var result = Refine(state, condition, truth);
        return result with { HasGap = result.HasGap || _activeTransferHasGap };
    }
    private void SpendTerm()
    {
        _token.ThrowIfCancellationRequested();
        if (_termWorkRemaining-- <= 0)
        {
            _termBudgetExceeded = true;
            throw new DataflowConvergenceException("The advisory term work budget was exhausted.");
        }
    }
    private CoreIrAdvisoryState Forget(CoreIrAdvisoryState state, IrVarId target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        var kind = _factory.GetTypeInfo(_factory.GetVariableInfo(target).Type).Kind;
        state = ForgetOrigins(state, target);
        return kind is IrTypeKind.String or IrTypeKind.Sequence or IrTypeKind.Reference ? _domain.SetReference(state, target, NullnessValue.MaybeNull, SequenceCardinalityDomain.Instance.Top) : _domain.Set(state, target, _domain.Range(target));
    }
    private static bool ReadsVariable(IrTerm term, IrVarId variable)
    {
        if (term is IrVariableTerm leaf)
        { return leaf.Variable == variable; }
        if (term is IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrNullTerm or IrEmptyArrayTerm)
        { return false; }
        var pending = new Stack<IrTerm>();
        pending.Push(term);
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (current is IrVariableTerm read && read.Variable == variable)
            { return true; }
            IrTraversal.PushChildren(current, pending);
        }
        return false;
    }
    private static CoreIrAdvisoryState ForgetOrigins(CoreIrAdvisoryState state, IrVarId target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        ImmutableDictionary<IrVarId, IrTerm>.Builder? origins = null;
        foreach (var pair in state.Origins)
        {
            if (pair.Key == target || ReadsVariable(pair.Value, target))
            {
                origins ??= state.Origins.ToBuilder();
                origins.Remove(pair.Key);
            }
        }
        return origins == null ? state : state with { Origins = origins.ToImmutable() };
    }
    private static CoreIrAdvisoryState CaptureOrigin(CoreIrAdvisoryState state, IrVarId target, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        state = ForgetOrigins(state, target);
        if (state.Reachable && !ReadsVariable(value, target) && value is IrVariableTerm or IrIntegerTerm or IrBooleanTerm or IrLengthTerm or
            IrBinaryTerm { Operator: IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.LessThan or IrBinaryOperator.LessThanOrEqual or IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual })
        { state = state with { Origins = state.Origins.SetItem(target, value) }; }
        return state;
    }
    private CoreIrAdvisoryState Transfer(IrBasicBlock block, CoreIrAdvisoryState state)
    {
        _activeTransferHasGap = state.HasGap;
        if (!state.Reachable)
        {
            return state;
        }

        foreach (var instruction in block.Instructions)
        {
            _token.ThrowIfCancellationRequested();
            if (instruction is IrAssignInstruction assign)
            {
                if (!_variableSet.Contains(assign.Target))
                { AddGap("target ownership"); state = _domain.Top; continue; }
                var kind = _factory.GetTypeInfo(assign.Value.Type).Kind;
                if (kind is IrTypeKind.String or IrTypeKind.Sequence or IrTypeKind.Reference)
                { var value = Reference(assign.Value, state); state = _domain.SetReference(state, assign.Target, value.Nullness, value.Cardinality); }
                else
                {
                    var value = Eval(assign.Value, state);
                    if (_markerSites?.ContainsKey(assign.Id) == true && !value.IsSingleton &&
                        ResolveCapturedScalar(state, assign.Value) is IrBinaryTerm markerComparison &&
                        !ReferenceEquals(markerComparison, assign.Value) &&
                        CoreIrScalarIntervalTransfer.TryTypeRange(_factory.GetTypeInfo(markerComparison.Left.Type), out _) &&
                        CoreIrScalarIntervalTransfer.TryTypeRange(_factory.GetTypeInfo(markerComparison.Right.Type), out _))
                    { value = Eval(markerComparison, state); }
                    state = _domain.Set(state, assign.Target, value);
                }
                state = CaptureOrigin(state, assign.Target, assign.Value);
                if (_markerSnapshots != null && _markerSites!.ContainsKey(assign.Id) && state.Reachable)
                {
                    _markerSnapshots.Add(new(assign, _domain.Get(state, assign.Target), state.HasGap || _activeTransferHasGap));
                }
            }
            else if (instruction is IrAllocationInstruction allocation)
            {
                if (allocation.Target is { } target)
                {
                    state = ForgetOrigins(state, target);
                    if (allocation.Length is { } length)
                    {
                        var value = Eval(length, state);
                        if (value.LowerBound < 0 || value.LowerBound == null)
                        { AddGap("negative allocation may fault"); state = Forget(state, target); }
                        else
                        {
                            state = _domain.SetReference(state, target, NullnessValue.NonNull, SequenceCardinalityDomain.Instance.Create(SequenceCardinalityKind.Top, value));
                        }
                    }
                    else
                    {
                        state = _domain.SetReference(state, target, NullnessValue.NonNull, SequenceCardinalityDomain.Instance.Top);
                    }
                }
            }
            else if (instruction is IrHavocInstruction havoc)
            {
                foreach (var variable in havoc.Variables)
                {
                    state = Forget(state, variable);
                }

                if (havoc.Origin == IrHavocOrigin.Approximation)
                {
                    AddGap("approximation havoc");
                }

                if (havoc.HavocKind != IrHavocKind.Variables)
                {
                    AddGap("memory havoc");
                }
            }
            else if (instruction is IrAssumeInstruction assume)
            {
                state = Refine(state, assume.Condition, true);
            }
            else if (instruction is IrCallInstruction call)
            {
                AddGap("unsupported call");
                if (call.Target is { } target)
                {
                    state = Forget(state, target);
                }
            }
            else if (instruction is IrLoadInstruction load)
            { AddGap("unsupported load"); state = Forget(state, load.Target); }
            else if (instruction is not (IrBranchInstruction or IrGotoInstruction or IrReturnInstruction or IrWriteInstruction or
                IrLockInstruction or IrThrowInstruction or IrExceptionalExitInstruction))
            { AddGap("unsupported instruction"); state = _domain.Top; }
            state = state with { HasGap = state.HasGap || _activeTransferHasGap };
            if (!state.Reachable)
            {
                break;
            }
        }
        return state;
    }
    private (NullnessValue Nullness, SequenceCardinalityValue Cardinality) Reference(IrTerm term, CoreIrAdvisoryState state, int depth = 0)
    {
        SpendTerm();
        if (depth > 128)
        { AddGap("term depth"); return (NullnessValue.MaybeNull, SequenceCardinalityDomain.Instance.Top); }
        if (term is IrNullTerm)
        {
            return (NullnessValue.Null, SequenceCardinalityDomain.Instance.Empty);
        }

        if (term is IrStringTerm text)
        {
            return (NullnessValue.NonNull, SequenceCardinalityDomain.Instance.KnownLength(_factory.GetString(text.Value).Length));
        }

        if (term is IrEmptyArrayTerm)
        {
            return (NullnessValue.NonNull, SequenceCardinalityDomain.Instance.Empty);
        }

        if (term is IrVariableTerm variable)
        { if (!_variableSet.Contains(variable.Variable)) { AddGap("read ownership"); } return (CoreIrAdvisoryDomain.GetNull(state, variable.Variable), CoreIrAdvisoryDomain.GetCard(state, variable.Variable)); }
        if (term is IrConditionalTerm conditional)
        {
            var condition = Eval(conditional.Condition, state, depth + 1);
            if (condition.IsSingleton)
            {
                return Reference(condition.SingletonValue != 0 ? conditional.WhenTrue : conditional.WhenFalse, state, depth + 1);
            }

            var a = Reference(conditional.WhenTrue, state, depth + 1);
            var b = Reference(conditional.WhenFalse, state, depth + 1);
            return (NullnessDomain.Instance.Join(a.Nullness, b.Nullness), SequenceCardinalityDomain.Instance.Join(a.Cardinality, b.Cardinality));
        }
        if (term is IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } concat)
        {
            var a = Reference(concat.Left, state, depth + 1);
            var b = Reference(concat.Right, state, depth + 1);
            var lo = (System.Numerics.BigInteger)(a.Cardinality.Length.LowerBound ?? 0) + (b.Cardinality.Length.LowerBound ?? 0);
            var hi = a.Cardinality.Length.UpperBound.HasValue && b.Cardinality.Length.UpperBound.HasValue ? (System.Numerics.BigInteger?)a.Cardinality.Length.UpperBound.Value + b.Cardinality.Length.UpperBound.Value : null;
            return (NullnessValue.NonNull, SequenceCardinalityDomain.Instance.Create(SequenceCardinalityKind.Top, IntervalValue.Range(lo <= int.MaxValue ? (long)lo : 0, hi <= int.MaxValue ? (long?)hi : null)));
        }
        AddGap("unsupported reference term");
        return (NullnessValue.MaybeNull, SequenceCardinalityDomain.Instance.Top);
    }
    private IntervalValue Eval(IrTerm term, CoreIrAdvisoryState state, int depth = 0)
    {
        SpendTerm();
        if (depth > 128)
        { AddGap("term depth"); return _domain.RangeType(term.Type); }
        var info = _factory.GetTypeInfo(term.Type);
        if (term is IrLengthTerm length)
        {
            return CoreIrAdvisoryDomain.Restrict(Reference(length.Value, state, depth + 1).Cardinality.Length, _domain.RangeType(term.Type));
        }

        if (term is IrBinaryTerm { Operator: IrBinaryOperator.Equal or IrBinaryOperator.NotEqual } nullComparison &&
            (nullComparison.Right is IrNullTerm ? nullComparison.Left : nullComparison.Left is IrNullTerm ? nullComparison.Right : null) is { } compared)
        {
            var value = Reference(compared, state, depth + 1).Nullness;
            if (value is NullnessValue.Null or NullnessValue.NonNull)
            {
                return IntervalValue.Constant((value == NullnessValue.Null) == (nullComparison.Operator == IrBinaryOperator.Equal) ? 1 : 0);
            }

            return IntervalValue.Range(0, 1);
        }
        if (term is IrBinaryTerm { Operator: IrBinaryOperator.StringEquals } stringEquality)
        {
            var left = Reference(stringEquality.Left, state, depth + 1).Nullness;
            var right = Reference(stringEquality.Right, state, depth + 1).Nullness;
            return left == NullnessValue.Null && right == NullnessValue.Null ? IntervalValue.Constant(1)
                : left == NullnessValue.Null && right == NullnessValue.NonNull ||
                    left == NullnessValue.NonNull && right == NullnessValue.Null ? IntervalValue.Constant(0)
                : IntervalValue.Range(0, 1);
        }
        if (term is IrIntegerTerm integer && CoreIrScalarIntervalTransfer.TryTypeRange(info, out _))
        {
            return IntervalValue.Constant(integer.Value);
        }

        if (term is IrBooleanTerm boolean)
        {
            return IntervalValue.Constant(boolean.Value ? 1 : 0);
        }

        if (term is IrVariableTerm variable)
        { if (!_variableSet.Contains(variable.Variable)) { AddGap("read ownership"); } return _domain.Get(state, variable.Variable); }
        if (term is IrUnaryTerm unary)
        {
            var value = Eval(unary.Operand, state, depth + 1);
            if (unary.Operator == IrUnaryOperator.Not)
            {
                return value.IsSingleton ? IntervalValue.Constant(value.SingletonValue == 0 ? 1 : 0) : IntervalValue.Range(0, 1);
            }

            if (CoreIrScalarIntervalTransfer.TryTypeRange(info, out _))
            {
                return CoreIrScalarIntervalTransfer.Negate(info, value);
            }
        }
        if (term is IrCastTerm cast && CoreIrScalarIntervalTransfer.TryTypeRange(info, out _) && CoreIrScalarIntervalTransfer.TryTypeRange(_factory.GetTypeInfo(cast.Operand.Type), out _))
        {
            return CoreIrScalarIntervalTransfer.Cast(_factory.GetTypeInfo(cast.Operand.Type), info, Eval(cast.Operand, state, depth + 1));
        }

        if (term is IrConditionalTerm conditional)
        {
            var condition = Eval(conditional.Condition, state, depth + 1);
            if (condition.IsSingleton)
            {
                return Eval(condition.SingletonValue != 0 ? conditional.WhenTrue : conditional.WhenFalse, state, depth + 1);
            }

            return IntervalDomain.Instance.Join(Eval(conditional.WhenTrue, state, depth + 1), Eval(conditional.WhenFalse, state, depth + 1));
        }
        if (term is IrBinaryTerm binary)
        {
            var left = Eval(binary.Left, state, depth + 1);
            if (binary.Operator == IrBinaryOperator.AndAlso && left.IsSingleton && left.SingletonValue == 0)
            {
                return IntervalValue.Constant(0);
            }

            if (binary.Operator == IrBinaryOperator.OrElse && left.IsSingleton && left.SingletonValue == 1)
            {
                return IntervalValue.Constant(1);
            }

            var right = Eval(binary.Right, state, depth + 1);
            if (binary.Operator is IrBinaryOperator.Add or IrBinaryOperator.Subtract or IrBinaryOperator.Multiply or IrBinaryOperator.Divide or IrBinaryOperator.Remainder && CoreIrScalarIntervalTransfer.TryTypeRange(info, out _))
            {
                return CoreIrScalarIntervalTransfer.Binary(binary.Operator, info, left, right);
            }

            if (binary.Operator is IrBinaryOperator.AndAlso or IrBinaryOperator.OrElse)
            {
                if (right.IsSingleton && right.SingletonValue == (binary.Operator == IrBinaryOperator.AndAlso ? 0 : 1))
                { return right; }
                return left.IsSingleton && right.IsSingleton ? IntervalValue.Constant(binary.Operator == IrBinaryOperator.AndAlso ? (left.SingletonValue != 0 && right.SingletonValue != 0 ? 1 : 0) : (left.SingletonValue != 0 || right.SingletonValue != 0 ? 1 : 0)) : IntervalValue.Range(0, 1);
            }

            if (binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.LessThan or IrBinaryOperator.LessThanOrEqual or IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual)
            {
                var leftInfo = _factory.GetTypeInfo(binary.Left.Type);
                var rightInfo = _factory.GetTypeInfo(binary.Right.Type);
                if ((leftInfo.Kind == IrTypeKind.Boolean || CoreIrScalarIntervalTransfer.TryTypeRange(leftInfo, out _)) &&
                    (rightInfo.Kind == IrTypeKind.Boolean || CoreIrScalarIntervalTransfer.TryTypeRange(rightInfo, out _)))
                {
                    var less = left.UpperBound < right.LowerBound;
                    var atMost = left.UpperBound <= right.LowerBound;
                    var greater = right.UpperBound < left.LowerBound;
                    var atLeast = right.UpperBound <= left.LowerBound;
                    bool? definite = binary.Operator switch
                    {
                        IrBinaryOperator.Equal => atMost && atLeast ? true : less || greater ? false : null,
                        IrBinaryOperator.NotEqual => atMost && atLeast ? false : less || greater ? true : null,
                        IrBinaryOperator.LessThan => less ? true : atLeast ? false : null,
                        IrBinaryOperator.LessThanOrEqual => atMost ? true : greater ? false : null,
                        IrBinaryOperator.GreaterThan => greater ? true : atMost ? false : null,
                        _ => atLeast ? true : less ? false : null
                    };
                    if (definite is { } result)
                    { return IntervalValue.Constant(result ? 1 : 0); }
                }
                return IntervalValue.Range(0, 1);
            }
        }
        if (IrFieldSites.IsFieldRead(_factory, term))
        { return _domain.RangeType(term.Type); }
        AddGap("unsupported term");
        return _domain.RangeType(term.Type);
    }

    private CoreIrAdvisoryState Refine(CoreIrAdvisoryState state, IrTerm condition, bool truth)
    {
        SpendTerm();
        if (!state.Reachable)
        {
            return state;
        }

        var evaluated = Eval(condition, state);
        if (evaluated.IsSingleton)
        {
            return (evaluated.SingletonValue != 0) == truth ? state : _domain.Bottom;
        }

        if (condition is IrBinaryTerm binary && binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.LessThan or
            IrBinaryOperator.LessThanOrEqual or IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual or IrBinaryOperator.StringEquals)
        {
            if (binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.StringEquals &&
                ((binary.Left, binary.Right) switch { (IrVariableTerm variable, IrNullTerm) => (IrVarId?)variable.Variable, (IrNullTerm, IrVariableTerm variable) => variable.Variable, _ => null }) is { } nullRoot)
            {
                var isNull = truth == (binary.Operator != IrBinaryOperator.NotEqual);
                return WalkAliases(state, nullRoot, (current, variable) => _domain.SetReference(current, variable, isNull ? NullnessDomain.Instance.AssumeNull(CoreIrAdvisoryDomain.GetNull(current, variable)) : NullnessDomain.Instance.AssumeNonNull(CoreIrAdvisoryDomain.GetNull(current, variable)), CoreIrAdvisoryDomain.GetCard(current, variable)));
            }
            if (binary.Operator == IrBinaryOperator.StringEquals) { return state; }
            var op = truth ? binary.Operator : binary.Operator switch { IrBinaryOperator.LessThan => IrBinaryOperator.GreaterThanOrEqual, IrBinaryOperator.LessThanOrEqual => IrBinaryOperator.GreaterThan, IrBinaryOperator.GreaterThan => IrBinaryOperator.LessThanOrEqual, IrBinaryOperator.GreaterThanOrEqual => IrBinaryOperator.LessThan, IrBinaryOperator.Equal => IrBinaryOperator.NotEqual, _ => IrBinaryOperator.Equal };
            var left = Bound(state, binary.Left); var right = Bound(state, binary.Right);
            if (right is { } rightBound) { state = RefineSide(state, binary.Left, rightBound, op); }
            if (state.Reachable && left is { } leftBound)
            { state = RefineSide(state, binary.Right, leftBound, op switch { IrBinaryOperator.LessThan => IrBinaryOperator.GreaterThan, IrBinaryOperator.LessThanOrEqual => IrBinaryOperator.GreaterThanOrEqual, IrBinaryOperator.GreaterThan => IrBinaryOperator.LessThan, IrBinaryOperator.GreaterThanOrEqual => IrBinaryOperator.LessThanOrEqual, _ => op }); }
            return state;
        }
        if (condition is IrVariableTerm boolVariable && _factory.GetTypeInfo(condition.Type).Kind == IrTypeKind.Boolean)
        {
            state = _domain.Set(state, boolVariable.Variable, IntervalValue.Constant(truth ? 1 : 0));
            var origin = ResolveCapturedScalar(state, condition);
            return origin is IrVariableTerm ? state : Refine(state, origin, truth);
        }

        if (condition is IrUnaryTerm { Operator: IrUnaryOperator.Not } negation) { return Refine(state, negation.Operand, !truth); }

        return state;
    }
    private static IrTerm ResolveCapturedScalar(CoreIrAdvisoryState state, IrTerm term)
    {
        var seen = ImmutableHashSet.CreateBuilder<IrVarId>();
        while (term is IrVariableTerm variable && seen.Add(variable.Variable))
        {

            if (!state.Origins.TryGetValue(variable.Variable, out var origin))
            { break; }
            term = origin;
        }
        return term;
    }
    private static CoreIrAdvisoryState WalkAliases(CoreIrAdvisoryState state, IrVarId root, Func<CoreIrAdvisoryState, IrVarId, CoreIrAdvisoryState> apply)
    {
        var seen = ImmutableHashSet.CreateBuilder<IrVarId>();
        var alias = root;
        while (state.Reachable && seen.Add(alias))
        {
            state = apply(state, alias);
            if (!state.Reachable || !state.Origins.TryGetValue(alias, out var origin) || origin is not IrVariableTerm source) { break; }
            alias = source.Variable;
        }
        return state;
    }
    private CoreIrAdvisoryState RefineSide(CoreIrAdvisoryState state, IrTerm term, IntervalValue bound, IrBinaryOperator op)
    {
        if (term is IrVariableTerm variable && _factory.GetTypeInfo(_factory.GetVariableInfo(variable.Variable).Type).Kind is IrTypeKind.Integer or IrTypeKind.Boolean)
        { state = WalkAliases(state, variable.Variable, (current, alias) => _domain.Set(current, alias, RefineInterval(_domain.Get(current, alias), op, bound))); }
        if (state.Reachable && ResolveCapturedScalar(state, term) is IrLengthTerm { Value: IrVariableTerm sequence })
        {
            state = WalkAliases(state, sequence.Variable, (current, alias) => _domain.SetReference(current, alias, CoreIrAdvisoryDomain.GetNull(current, alias), SequenceCardinalityDomain.Instance.Create(SequenceCardinalityKind.Top, RefineInterval(CoreIrAdvisoryDomain.GetCard(current, alias).Length, op, bound))));
        }
        return state;
    }
    private IntervalValue? Bound(CoreIrAdvisoryState state, IrTerm term) => ResolveCapturedScalar(state, term) switch
    {
        IrIntegerTerm integer => IntervalValue.Constant(integer.Value), IrBooleanTerm boolean => IntervalValue.Constant(boolean.Value ? 1 : 0),
        IrVariableTerm variable => _domain.Get(state, variable.Variable), IrLengthTerm { Value: IrVariableTerm sequence } => CoreIrAdvisoryDomain.GetCard(state, sequence.Variable).Length,
        _ => null
    };
    private static IntervalValue RefineInterval(IntervalValue value, IrBinaryOperator op, IntervalValue bound)
    {
        var intervals = IntervalDomain.Instance;
        return op switch
        {
            IrBinaryOperator.LessThan => bound.UpperBound is { } upper ? upper == long.MinValue ? IntervalValue.Bottom : intervals.AssumeAtMost(value, upper - 1) : value,
            IrBinaryOperator.LessThanOrEqual => bound.UpperBound is { } upper ? intervals.AssumeAtMost(value, upper) : value,
            IrBinaryOperator.GreaterThan => bound.LowerBound is { } lower ? lower == long.MaxValue ? IntervalValue.Bottom : intervals.AssumeAtLeast(value, lower + 1) : value,
            IrBinaryOperator.GreaterThanOrEqual => bound.LowerBound is { } lower ? intervals.AssumeAtLeast(value, lower) : value,
            IrBinaryOperator.Equal => intervals.AssumeAtMost(intervals.AssumeAtLeast(value, bound.LowerBound ?? long.MinValue), bound.UpperBound ?? long.MaxValue),
            IrBinaryOperator.NotEqual when bound.IsSingleton && value.LowerBound == bound.SingletonValue => bound.SingletonValue == long.MaxValue ? IntervalValue.Bottom : intervals.AssumeAtLeast(value, bound.SingletonValue + 1),
            IrBinaryOperator.NotEqual when bound.IsSingleton && value.UpperBound == bound.SingletonValue => bound.SingletonValue == long.MinValue ? IntervalValue.Bottom : intervals.AssumeAtMost(value, bound.SingletonValue - 1),
            _ => value
        };
    }
}
