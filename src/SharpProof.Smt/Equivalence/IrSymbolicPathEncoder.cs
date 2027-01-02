namespace SharpProof.Smt;

internal sealed class IrSymbolicPathEncoder
{
    internal const int MaximumSteps = 4096;
    internal sealed class ConstructionLimitException : Exception;
    internal sealed record Edge(IrTerm Reach, Dictionary<IrVarId, IrTerm> State, IrTerm? PendingException);

    private readonly IrFactory _factory;
    private readonly string _variablePrefix;
    private readonly OperationId? _fixedSite;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<IrTerm, OperationId, string> _emitFact;
    private readonly Action<IrTerm, OperationId> _emitExceptionFact;
    private readonly Action<IrVarId> _recordModelVariable;
    private readonly Dictionary<IrBlockId, List<Edge>> _incoming = [];
    private int _freshCounter;
    private int _remainingWork;

    internal IrSymbolicPathEncoder(IrFactory factory, string variablePrefix, int maximumWork,
        CancellationToken cancellationToken, Action<IrTerm, OperationId, string> emitFact,
        Action<IrTerm, OperationId>? emitExceptionFact = null, Action<IrVarId>? recordModelVariable = null,
        OperationId? fixedSite = null)
    {
        _factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        _variablePrefix = ArgumentNullGuard.NotNull(variablePrefix, nameof(variablePrefix));
        _remainingWork = maximumWork;
        _cancellationToken = cancellationToken;
        _emitFact = ArgumentNullGuard.NotNull(emitFact, nameof(emitFact));
        _emitExceptionFact = emitExceptionFact ?? ((predicate, site) => _emitFact(predicate, site, "exception-kind"));
        _recordModelVariable = recordModelVariable ?? (static _ => { });
        _fixedSite = fixedSite;
    }

    internal int RemainingWork => _remainingWork;
    internal bool TryGetPredecessors(IrBlockId blockId, out List<Edge> predecessors) =>
        _incoming.TryGetValue(blockId, out predecessors!) && predecessors.Count > 0;
    internal void SeedEntry(IrBlockId entry, Dictionary<IrVarId, IrTerm> initialState) =>
        _incoming[entry] = [new(_factory.Boolean(true), initialState, null)];

    internal int CountInstructions(IrProgram program, ImmutableArray<IrBlockId> order, Action<IrBlockId, int>? onBlock = null)
    {
        var total = 0;
        for (var i = 0; i < order.Length; i++)
        {
            Spend();
            var blockId = order[i];
            onBlock?.Invoke(blockId, i);
            if ((total += program.GetBlock(blockId).Instructions.Length) > MaximumSteps)
            { throw new ConstructionLimitException(); }
        }
        return total;
    }

    internal IrTerm EnterBlock(List<Edge> predecessors, OperationId site)
    {
        var reach = Fresh(_factory.BooleanType, "reach");
        EmitFact(Equal(reach, DisjoinEdges(predecessors)), site, "reach");
        return reach;
    }

    internal Dictionary<IrVarId, IrTerm> MergeStates(List<Edge> predecessors, OperationId site,
        Func<IrVarId, IrTypeId>? resolveType = null, Func<List<Edge>, IrVarId, IrTerm?>? customMerge = null,
        Action<IrVarId, IrTerm, List<Edge>>? onPhi = null, List<IrVarId>? stateOrder = null)
    {
        var first = predecessors[0].State;
        var merged = new Dictionary<IrVarId, IrTerm>(first.Count);
        var keys = first.Keys.ToArray();
        Array.Sort(keys, static (a, b) => a.Value.CompareTo(b.Value));
        foreach (var variable in keys)
        {
            Spend(predecessors.Count);
            var initial = first[variable];
            var allPresent = true;
            var allSame = true;
            for (var p = 1; p < predecessors.Count; p++)
            {
                if (!predecessors[p].State.TryGetValue(variable, out var candidate))
                { allPresent = false; break; }
                allSame &= candidate.Id == initial.Id;
            }
            if (!allPresent)
            { continue; }
            if (allSame)
            { merged.Add(variable, initial); stateOrder?.Add(variable); continue; }
            if (customMerge?.Invoke(predecessors, variable) is { } custom)
            { merged.Add(variable, custom); stateOrder?.Add(variable); continue; }
            var phi = Fresh(resolveType?.Invoke(variable) ?? initial.Type, "phi");
            foreach (var pred in predecessors)
            { EmitFact(Guard(pred.Reach, Equal(phi, pred.State[variable])), site, "phi"); }
            onPhi?.Invoke(variable, phi, predecessors);
            merged.Add(variable, phi);
            stateOrder?.Add(variable);
        }
        return merged;
    }

    internal IrTerm? MergePendingExceptions(List<Edge> predecessors, OperationId site)
    {
        if (predecessors.Exists(static e => e.PendingException is null))
        { return null; }
        var first = predecessors[0].PendingException!;
        if (predecessors.TrueForAll(e => e.PendingException!.Id == first.Id))
        { return first; }
        var merged = Fresh(_factory.IntegerType, "exc_phi");
        foreach (var pred in predecessors)
        { Spend(); _emitExceptionFact(Guard(pred.Reach, Equal(merged, pred.PendingException!)), _fixedSite ?? site); }
        return merged;
    }

    internal void AddEdge(IrBlockId destination, IrTerm condition, Dictionary<IrVarId, IrTerm> state,
        IrTerm? pendingException, OperationId site)
    {
        Spend(state.Count);
        var edge = Fresh(_factory.BooleanType, "edge");
        EmitFact(Equal(edge, condition), site, "edge");
        if (!_incoming.TryGetValue(destination, out var predecessors))
        { _incoming.Add(destination, predecessors = []); }
        predecessors.Add(new(edge, new Dictionary<IrVarId, IrTerm>(state), pendingException));
    }

    internal bool TryEncodeTerminator(IrInstruction instruction, IrTerm reach, Dictionary<IrVarId, IrTerm> state,
        IrTerm? pendingException, Func<IrTerm, Dictionary<IrVarId, IrTerm>, IrTerm?> resolveTerm,
        Func<IrThrowInstruction, int> exceptionCode, Action<IrTerm, IrTerm> onExceptionalExit,
        out bool ok, Action<IrTerm>? onThrow = null)
    {
        switch (instruction)
        {
            case IrBranchInstruction branch:
                if (resolveTerm(branch.Condition, state) is not { } condition)
                { ok = false; return true; }
                AddEdge(branch.WhenTrue, And(reach, condition), state, pendingException, branch.Operation);
                AddEdge(branch.WhenFalse, And(reach, Not(condition)), state, pendingException, branch.Operation);
                ok = true; return true;
            case IrGotoInstruction go:
                AddEdge(go.Target, reach, state, pendingException, go.Operation);
                ok = true; return true;
            case IrThrowInstruction thrown:
                onThrow?.Invoke(reach);
                AddEdge(thrown.Target, reach, state, _factory.Integer(exceptionCode(thrown)), thrown.Operation);
                ok = true; return true;
            case IrExceptionalExitInstruction:
                if (pendingException is null)
                { ok = false; return true; }
                onExceptionalExit(reach, pendingException);
                ok = true; return true;
            default:
                ok = true; return false;
        }
    }

    internal IrTerm CompleteNormalPaths(IEnumerable<IrTerm> returnReaches, OperationId site)
    {
        IrTerm disjunction = _factory.Boolean(false);
        foreach (var reach in returnReaches)
        { Spend(); disjunction = Or(disjunction, reach); }
        var normal = Fresh(_factory.BooleanType, "normal");
        EmitFact(Equal(normal, disjunction), site, "normal-completion");
        return normal;
    }

    internal IrVariableTerm Fresh(IrTypeId type, string? tag = null)
    {
        Spend();
        var counter = (_freshCounter++).ToString(CultureInfo.InvariantCulture);
        var variable = _factory.CreateVariable(tag is null ? _variablePrefix + ":" + counter : _variablePrefix + ":" + tag + ":" + counter, type);
        _recordModelVariable(variable);
        return _factory.Variable(variable);
    }

    internal void EmitFact(IrTerm predicate, OperationId site, string kind) { Spend(); _emitFact(predicate, _fixedSite ?? site, kind); }
    internal void Spend(int amount = 1)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_remainingWork < amount)
        { throw new ConstructionLimitException(); }
        _remainingWork -= amount;
    }

    internal IrTerm DisjoinEdges(List<Edge> edges)
    {
        var result = edges[0].Reach;
        for (var i = 1; i < edges.Count; i++)
        { Spend(); result = Or(result, edges[i].Reach); }
        return result;
    }

    internal IrTerm Equal(IrTerm left, IrTerm right) => _factory.Binary(IrBinaryOperator.Equal, left, right);
    internal IrTerm And(IrTerm left, IrTerm right) => _factory.Binary(IrBinaryOperator.AndAlso, left, right);
    internal IrTerm Or(IrTerm left, IrTerm right) => _factory.Binary(IrBinaryOperator.OrElse, left, right);
    internal IrTerm Not(IrTerm value) => _factory.Unary(IrUnaryOperator.Not, value);
    internal IrTerm Guard(IrTerm reach, IrTerm predicate) => Or(Not(reach), predicate);
}
