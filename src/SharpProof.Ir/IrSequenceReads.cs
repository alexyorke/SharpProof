using System.Collections;

namespace SharpProof.Ir;

// Reading an incoming object is observable until every path has replaced
// the particular value with a local allocation or literal.
internal static class IrSequenceReads
{
    internal static ImmutableHashSet<IrInstructionId> Readers(IrProgram program, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(program, nameof(program));
        var variables = program.Blocks.SelectMany(block => block is null
            ? throw new ArgumentNullException(nameof(block)) : block.Instructions)
            .SelectMany(IrInstructionFacts.WrittenVariables).Distinct()
            .Select(static (variable, bit) => (variable, bit)).ToImmutableDictionary(row => row.variable, row => row.bit);
        var predecessors = ImmutableDictionary.CreateBuilder<IrBlockId, ImmutableArray<IrBlockId>.Builder>();
        var successors = ImmutableDictionary.CreateBuilder<IrBlockId, ImmutableArray<IrBlockId>.Builder>();
        foreach (var block in program.Blocks)
        {
            predecessors.Add(block.Id, ImmutableArray.CreateBuilder<IrBlockId>());
            successors.Add(block.Id, ImmutableArray.CreateBuilder<IrBlockId>());
        }
        foreach (var block in program.Blocks)
        {
            if (IrInstructionFacts.TryGetSuccessors(block.Terminator) is not { } targets)
            { continue; }
            foreach (var target in ImmutableArray.Create(targets.First, targets.Second))
            {
                if (target is { } next)
                {
                    predecessors[next].Add(block.Id);
                    successors[block.Id].Add(next);
                }
            }
        }
        // Start at the top of the must-analysis lattice and only remove
        // facts. The entry's incoming values are never assumed fresh. A set is
        // one bit per written variable: large bodies have thousands of both.
        var outgoing = ImmutableDictionary.CreateBuilder<IrBlockId, BitArray>();
        foreach (var block in program.Blocks)
        { outgoing.Add(block.Id, new BitArray(variables.Count, true)); }
        var pendingBlocks = new Queue<IrBlockId>(program.Blocks.Select(block => block.Id));
        var queued = new HashSet<IrBlockId>(pendingBlocks);
        while (pendingBlocks.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = pendingBlocks.Dequeue();
            queued.Remove(id);
            var fresh = Incoming(id);
            foreach (var instruction in program.GetBlock(id).Instructions)
            { Transfer(instruction, variables, fresh); }
            if (Same(outgoing[id], fresh))
            { continue; }
            outgoing[id] = fresh;
            foreach (var next in successors[id])
            {
                if (queued.Add(next))
                { pendingBlocks.Enqueue(next); }
            }
        }

        var readers = ImmutableHashSet.CreateBuilder<IrInstructionId>();
        foreach (var block in program.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fresh = Incoming(block.Id);
            foreach (var instruction in block.Instructions)
            {
                var pending = ImmutableStack<IrTerm>.Empty;
                var visited = ImmutableHashSet.CreateBuilder<IrId>();
                foreach (var root in IrInstructionFacts.ReadTerms(instruction))
                { pending = pending.Push(root); }
                while (!pending.IsEmpty)
                {
                    var term = pending.Peek();
                    pending = pending.Pop();
                    if (!visited.Add(term.Id))
                    { continue; }
                    if (term is IrSequenceAccessTerm { Sequence: var accessed } && !IsLocal(accessed, variables, fresh) ||
                        term is IrLengthTerm { Value: var measured } && !IsLocal(measured, variables, fresh) ||
                        IrFieldSites.IsFieldRead(program.Factory, term) && !IsLocal(((IrOpaqueTerm)term).Receiver!, variables, fresh))
                    {
                        readers.Add(instruction.Id);
                        break;
                    }
                    pending = IrTraversal.PushChildren(term, pending);
                }
                Transfer(instruction, variables, fresh);
            }
        }
        return readers.ToImmutable();

        BitArray Incoming(IrBlockId block)
        {
            RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
            var previous = predecessors[block];
            if (block == program.Entry || previous.Count == 0)
            { return new BitArray(variables.Count); }
            var fresh = new BitArray(outgoing[previous[0]]);
            for (var index = 1; index < previous.Count; index++)
            { fresh.And(outgoing[previous[index]]); }
            return fresh;
        }
    }

    private static bool Same(BitArray first, BitArray second)
    {
        ArgumentNullGuard.NotNull(first, nameof(first));
        ArgumentNullGuard.NotNull(second, nameof(second));
        var bit = 0;
        while (bit < first.Length && first[bit] == second[bit])
        { bit++; }
        return bit == first.Length;
    }

    private static void Transfer(IrInstruction instruction, ImmutableDictionary<IrVarId, int> variables, BitArray fresh)
    {
        ArgumentNullGuard.NotNull(instruction, nameof(instruction));
        ArgumentNullGuard.NotNull(variables, nameof(variables));
        ArgumentNullGuard.NotNull(fresh, nameof(fresh));
        // Evaluate assignment provenance before removing the old target value.
        var local = instruction is IrAllocationInstruction ||
            instruction is IrAssignInstruction assign && IsLocal(assign.Value, variables, fresh);
        foreach (var variable in IrInstructionFacts.WrittenVariables(instruction))
        { fresh[variables[variable]] = local; }
    }

    private static bool IsLocal(IrTerm sequence, ImmutableDictionary<IrVarId, int> variables, BitArray fresh)
    {
        ArgumentNullGuard.NotNull(sequence, nameof(sequence));
        ArgumentNullGuard.NotNull(variables, nameof(variables));
        ArgumentNullGuard.NotNull(fresh, nameof(fresh));
        return sequence switch
        {
            IrVariableTerm variable => variables.TryGetValue(variable.Variable, out var bit) && fresh[bit],
            IrStringTerm or IrEmptyArrayTerm => true,
            IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } concat => IsLocal(concat.Left, variables, fresh) && IsLocal(concat.Right, variables, fresh),
            IrConditionalTerm conditional => IsLocal(conditional.WhenTrue, variables, fresh) && IsLocal(conditional.WhenFalse, variables, fresh),
            IrCastTerm cast => IsLocal(cast.Operand, variables, fresh),
            _ => false
        };
    }
}
