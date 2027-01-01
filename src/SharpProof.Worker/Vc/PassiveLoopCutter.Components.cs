namespace SharpProof.Worker;

internal sealed partial class PassiveLoopCutter
{
    private sealed record ExceptionComponent(ImmutableArray<IrBlockId> Blocks, ImmutableArray<IrVarId> Writes, bool ForgetsHeap,
        ImmutableArray<IrThrowInstruction> Throws)
    {
        public ImmutableArray<IrBlockId> Blocks { get; init; } = Blocks.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Blocks)) : Blocks;
        public ImmutableArray<IrVarId> Writes { get; init; } = Writes.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Writes)) : Writes;
        public ImmutableArray<IrThrowInstruction> Throws { get; init; } = Throws.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Throws)) : Throws;
    }

    private bool FindExceptionComponents()
    {
        var visited = new HashSet<IrBlockId>();
        var immutable = new HashSet<IrVarId>();
        foreach (var parameter in _candidate.Parameters)
        { Spend(); immutable.Add(parameter.Entry); immutable.Add(parameter.Old); }
        // A skipped iteration can change the pending exception. A fresh throw on every exit edge replaces it.
        var freshExits = _reachableOrder.All(block => _candidate.Program.GetBlock(block).Terminator is not IrExceptionalExitInstruction ||
            _predecessors[block].All(source => _candidate.Program.GetBlock(source).Terminator is IrThrowInstruction));
        var pending = new Stack<IrBlockId>();
        for (var ordinal = _finished.Count - 1; ordinal >= 0; ordinal--)
        {
            Spend();
            var first = _finished[ordinal];
            if (visited.Contains(first))
            { continue; }
            var nodes = new HashSet<IrBlockId>();
            pending.Clear();
            pending.Push(first);
            while (pending.Count != 0)
            {
                Spend();
                var block = pending.Pop();
                if (!visited.Add(block))
                { continue; }
                nodes.Add(block);
                if (_predecessors.TryGetValue(block, out var predecessors))
                {
                    foreach (var predecessor in predecessors)
                    { Spend(); pending.Push(predecessor); }
                }
            }
            if (nodes.Count == 1 && !Targets(_candidate.Program.GetBlock(first).Terminator).Contains(first))
            { continue; }
            var blocks = nodes.OrderBy(block => block.Value).ToImmutableArray();
            var instructions = blocks.SelectMany(block => _candidate.Program.GetBlock(block).Instructions).ToImmutableArray();
            Spend(instructions.Length);
            var writes = WrittenVariables(instructions);
            Spend(writes.Length);
            if (instructions.Any(instruction => instruction is IrAssumeInstruction) || writes.Any(immutable.Contains))
            { return false; }
            var throws = instructions.OfType<IrThrowInstruction>().ToImmutableArray();
            if (throws.IsEmpty)
            { continue; }
            // Only entries and backedges cross the cut. Internal throws still reach their original handlers.
            var singleHeader = freshExits && blocks.All(target =>
                !_predecessors.TryGetValue(target, out var incoming) || incoming.All(source =>
                    nodes.Contains(source) && !_backEdges.Contains((source, target)) ||
                    target == first && _candidate.Program.GetBlock(source).Terminator is not IrThrowInstruction));
            if (singleHeader)
            { continue; }
            var forgetsHeap = instructions.Any(instruction => instruction is IrCallInstruction ||
                instruction is IrHavocInstruction { HavocKind: IrHavocKind.Memory or IrHavocKind.VariablesAndMemory } ||
                instruction is IrWriteInstruction write && (write.IsFieldStore || write.Index != null ||
                    write.Region is IrWriteRegion.Field or IrWriteRegion.Element or IrWriteRegion.Parameter or IrWriteRegion.Unknown));
            var component = new ExceptionComponent(blocks, writes, forgetsHeap, throws);
            foreach (var block in blocks)
            { Spend(); _exceptionComponents.Add(block, component); }
        }
        return true;
    }

    private ImmutableArray<IrVarId> WrittenVariables(ImmutableArray<IrInstruction> instructions)
    {
        var writes = new HashSet<IrVarId>();
        foreach (var instruction in instructions)
        {
            Spend();
            foreach (var variable in IrInstructionFacts.WrittenVariables(instruction))
            { Spend(); writes.Add(variable); }
        }
        Spend(writes.Count);
        return [.. writes.OrderBy(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable.Value))];
    }
}
