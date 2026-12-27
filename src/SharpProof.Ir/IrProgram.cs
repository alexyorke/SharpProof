namespace SharpProof.Ir;

internal abstract partial class IrInstruction
{
    public bool IsTerminal => Kind is IrInstructionKind.Branch
        or IrInstructionKind.Goto or IrInstructionKind.Return
        or IrInstructionKind.Throw or IrInstructionKind.ExceptionalExit;
}

internal sealed partial class IrBasicBlock
{
    internal IIrTerminator ControlFlow { get; }

    public IrInstruction Terminator => ControlFlow.Instruction;
}

internal sealed partial class IrProgram
{
    internal IrProgram(
        IrFactory factory, long scope, IrBlockId entry, ImmutableArray<IrBasicBlock> blocks)
    {
        RepositoryParameterGuard.RequireInitialized(blocks.IsDefault, nameof(blocks), "Blocks must be initialized.");

        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        (Factory, Scope, Entry, Blocks) = (factory, scope, entry, blocks);
    }

    public IrBasicBlock GetBlock(IrBlockId id)
    {
        if (id.Scope != Scope)
        {
            throw new ArgumentException(
                "The block identifier belongs to a different program.",
                nameof(id));
        }

        return Blocks[ArgumentNullGuard.RequireIndex(
            id.Value,
            Blocks.Length,
            nameof(id))];
    }

    // A nested result needs a direct allocation on every value-returning
    // path. A disconnected CFG exit may contain a void return.
    internal bool HasFreshArrayResult(IrVarId result)
    {
        RepositoryParameterGuard.ThrowIfInvalid(result.IsDefault, nameof(result));
        var found = false;
        foreach (var block in Blocks)
        {
            if (block.Terminator is not IrReturnInstruction { Value: not null } returned)
            { continue; }
            var instructions = block.Instructions;
            if (found || returned.Value is not IrVariableTerm value || value.Variable != result || instructions.Length < 2 ||
                instructions[instructions.Length - 2] is not IrAssignInstruction { Value: IrVariableTerm source } assign ||
                assign.Target != result || !IsFreshAllocation(source.Variable, value.Type))
            { return false; }
            found = true;
        }
        return found;
    }

    private bool IsFreshAllocation(IrVarId variable, IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        // Lowering can copy the allocation into a local and then capture the
        // value read from that local. No other copy or reassignment is allowed.
        for (var copy = 0; copy <= 2; copy++)
        {
            var definitions = Blocks.SelectMany(block => block.Instructions)
                .Where(instruction => IrInstructionFacts.WrittenVariables(instruction).Contains(variable))
                .Take(3).ToArray();
            if (definitions.Length == 1 && definitions[0] is IrAllocationInstruction allocation)
            { return allocation.AllocatedType == type && allocation.Length != null && allocation.InitialValues.IsEmpty; }
            // A declared local can also have a default null assignment on entry.
            if (!(definitions.Length == 1 || definitions.Length == 2 && definitions[0] is IrAssignInstruction { Value: IrNullTerm } &&
                    GetBlock(Entry).Instructions.Contains(definitions[0])) ||
                definitions[definitions.Length - 1] is not IrAssignInstruction { Value: IrVariableTerm value })
            { return false; }
            variable = value.Variable;
        }
        return false;
    }
}
