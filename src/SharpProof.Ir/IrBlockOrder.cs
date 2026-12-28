namespace SharpProof.Ir;

internal enum IrAcyclicOrderFailure
{
    None,
    ResourceLimit,
    CyclicControlFlow,
    UnsupportedInstruction
}

internal static class IrBlockOrder
{
    internal static ImmutableArray<IrBlockId> TryCreateAcyclicOrder(
        IrProgram program,
        Func<int, bool> spend,
        out IrAcyclicOrderFailure failure)
    {
        program = RepositoryParameterGuard.NotNull(program, nameof(program));

        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));

        var blockCapacity = program.Blocks.Length;
        var states = ImmutableArray.CreateBuilder<byte>(blockCapacity);
        states.Count = blockCapacity;
        var pending = new Stack<(IrBlockId Block, bool Exit)>();
        var result = ImmutableArray.CreateBuilder<IrBlockId>(blockCapacity);
        pending.Push((program.Entry, false));
        while (pending.Count != 0)
        {
            if (!spend(1))
            {
                failure = IrAcyclicOrderFailure.ResourceLimit;
                return default;
            }

            var frame = pending.Pop();
            if (frame.Exit)
            {
                states[frame.Block.Value] = 2;
                result.Add(frame.Block);

                continue;
            }

            var block = program.GetBlock(frame.Block);
            var state = states[frame.Block.Value];
            if (state != 0)
            {
                if (state == 2)
                {
                    continue;
                }

                failure = IrAcyclicOrderFailure.CyclicControlFlow;
                return default;
            }

            states[frame.Block.Value] = 1;
            pending.Push((frame.Block, true));
            switch (block.Terminator)
            {
                case IrBranchInstruction branch:
                    pending.Push((branch.WhenFalse, false));
                    pending.Push((branch.WhenTrue, false));
                    break;
                case IrGotoInstruction go:
                    pending.Push((go.Target, false));
                    break;
                case IrThrowInstruction thrown:
                    pending.Push((thrown.Target, false));
                    break;
            }
        }

        failure = IrAcyclicOrderFailure.None;
        result.Reverse();
        return result.ToImmutable();
    }

}
