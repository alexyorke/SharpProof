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

    // A return must publish the actual value assigned on this path, including
    // null and aliases of inputs. Freshness follows only from an allocation.
    internal bool HasAssignedArrayResult(IrVarId result)
    {
        RepositoryParameterGuard.ThrowIfInvalid(result.IsDefault, nameof(result));
        foreach (var block in Blocks)
        {
            // The graph may retain an unreachable, valueless exit. The
            // normal control-flow checks reject any reachable void return.
            if (block.Terminator is not IrReturnInstruction { Value: not null } returned)
            { continue; }
            var instructions = block.Instructions;
            if (returned.Value is not IrVariableTerm value || value.Variable != result || instructions.Length < 2 ||
                instructions[instructions.Length - 2] is not IrAssignInstruction assign || assign.Target != result ||
                assign.Value is IrVariableTerm source && source.Variable == result)
            { return false; }
        }
        return true;
    }
}
