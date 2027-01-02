namespace SharpProof.Worker;

internal static class LoopInvariantCandidates
{
    internal const int MaximumPerLoop = 48;

    internal static ImmutableArray<PassiveLoopCutter.Invariant> Generate(PassiveCallableCandidate candidate,
        ImmutableArray<PassiveLoopCutter.Loop> loops, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (loops.IsDefault)
        { throw new ArgumentException("Loops must be initialized.", nameof(loops)); }
        var factory = candidate.Factory;
        var invariants = ImmutableArray.CreateBuilder<PassiveLoopCutter.Invariant>();
        foreach (var loop in loops)
        {
            var (tracked, anchors) = State(candidate, loop, cancellationToken);
            var conditions = ImmutableArray.CreateBuilder<IrTerm>();
            for (var ordinal = 0; ordinal < tracked.Length; ordinal++)
            {
                var value = tracked[ordinal];
                var type = value.Type;
                if (type == factory.BooleanType)
                {
                    conditions.Add(value);
                    conditions.Add(factory.Unary(IrUnaryOperator.Not, value));
                    continue;
                }
                if (factory.GetTypeInfo(type) is not { Kind: IrTypeKind.Integer, Width: > 0 })
                { continue; }
                var others = anchors.Concat(tracked.Skip(ordinal + 1)).Append(factory.Integer(type, 0L));
                foreach (var other in others.Where(other => other.Type == type).Distinct())
                {
                    conditions.Add(factory.Binary(IrBinaryOperator.LessThanOrEqual, value, other));
                    conditions.Add(factory.Binary(IrBinaryOperator.LessThanOrEqual, other, value));
                    conditions.Add(factory.Binary(IrBinaryOperator.LessThan, value, other));
                }
            }
            invariants.AddRange(conditions.ToImmutable().Where(condition => condition is not IrBooleanTerm).Distinct()
                .Take(MaximumPerLoop).Select(condition => new PassiveLoopCutter.Invariant(loop.Header, condition)));
        }
        return invariants.ToImmutable();
    }

    internal static (ImmutableArray<IrTerm> Tracked, ImmutableArray<IrTerm> Anchors) State(PassiveCallableCandidate candidate,
        PassiveLoopCutter.Loop loop, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(loop);
        var factory = candidate.Factory;
        var written = new HashSet<IrVarId>(loop.Writes);
        var read = new HashSet<IrVarId>();
        var visitedRead = new HashSet<IrId>();
        var pendingRead = new Stack<IrTerm>();
        var constants = new HashSet<IrTerm>();
        var lengths = new List<IrTerm>();
        var copies = new Dictionary<IrVarId, IrTerm?>();
        foreach (var block in loop.Blocks.OrderBy(block => block.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(block)) : (block.Value)))
        {
            foreach (var instruction in candidate.Program.GetBlock(block).Instructions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IrTerm? term = instruction switch
                {
                    IrAssignInstruction assign => assign.Value,
                    IrBranchInstruction branch => branch.Condition,
                    _ => null
                };
                if (instruction is IrAssignInstruction copy)
                {
                    var source = copy.Value is IrVariableTerm { Variable: var original } && !written.Contains(original) ? copy.Value : null;
                    copies[copy.Target] = copies.TryGetValue(copy.Target, out var previous) && previous?.Id != source?.Id ? null : source;
                }
                else if (instruction is IrHavocInstruction havoc)
                {
                    foreach (var variable in havoc.Variables)
                    { copies[variable] = null; }
                }
                if (term == null)
                { continue; }
                IrTraversal.CollectVariablesInto(term, read, visitedRead, pendingRead);
                _ = IrTraversal.Any(term, child =>
                {
                    System.ArgumentNullException.ThrowIfNull(child);
                    if (child is IrLengthTerm)
                    { lengths.Add(child); }
                    return false;
                });
                if (instruction is IrBranchInstruction)
                {
                    _ = IrTraversal.Any(term, child =>
                    {
                        System.ArgumentNullException.ThrowIfNull(child);
                        if (child is IrIntegerTerm)
                        { constants.Add(child); }
                        return false;
                    });
                }
            }
        }
        var entering = new HashSet<IrVarId>();
        foreach (var parameter in candidate.Parameters)
        {
            entering.Add(parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault
                ? throw new ArgumentException("Value must be initialized.", nameof(candidate))
                : parameter.Current);
            entering.Add(parameter.Old);
        }
        foreach (var block in candidate.Program.Blocks.Where(block => !loop.Blocks.Contains(block.Id)))
        {
            foreach (var instruction in block.Instructions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (instruction is IrAssignInstruction assign)
                { entering.Add(assign.Target); }
            }
        }
        var snapshots = new Dictionary<IrVarId, IrTerm>(candidate.Parameters.Length * 2);
        foreach (var parameter in candidate.Parameters)
        {
            var old = factory.Variable(parameter.Old);
            snapshots.Add(parameter.Entry, old);
            snapshots.Add(parameter.Current, old);
        }
        var entered = loop.Fields.Select(field => IrSubstitution.Substitute(factory, field, snapshots)).Where(field => !loop.Fields.Contains(field));
        var resolved = new Dictionary<IrVarId, IrTerm>();
        foreach (var pair in copies)
        {
            if (pair.Value != null)
            { resolved.Add(pair.Key, pair.Value); }
        }
        var fixedLengths = lengths.Select(length => IrSubstitution.Substitute(factory, length, resolved))
            .Where(length => IrTraversal.CollectVariables(length).All(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (!written.Contains(variable)))).Distinct();
        var anchors = read.Where(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (!written.Contains(variable))).OrderBy(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable.Value))
            .Select(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : ((IrTerm)factory.Variable(variable))).Concat(entered).Concat(fixedLengths)
            .Concat(constants.OrderBy(constant => constant.Id.Value)).ToImmutableArray();
        return ([.. loop.Writes.Where(entering.Contains).OrderBy(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable.Value))
            .Select(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : ((IrTerm)factory.Variable(variable))).Concat(loop.Fields)], anchors);
    }
}
