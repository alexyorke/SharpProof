namespace SharpProof.Ir;

// A write to an array the body created and never let escape, or to the
// object a constructor is initializing before it escapes, cannot be observed
// by a caller. It keeps its region, so reads after it remain approximations.
internal static class IrWriteSites
{
    private const string FreshPrefix = "FreshWrite@";
    // A loop cut's store of an unknown value into a location the loop stores
    // to: it forgets that location only and is no write of the program.
    private const string LoopCellPrefix = "LoopCell@";

    internal static IrOperationLabel Fresh(int position)
    {
        return new(FreshPrefix, position);
    }

    internal static IrOperationLabel LoopCell(int block)
    {
        return new(LoopCellPrefix, block);
    }

    internal static bool IsLoopCell(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return IrOperationSites.Label(factory, write.Operation).StartsWith(LoopCellPrefix);
    }

    internal static bool IsObservable(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return write.Region != IrWriteRegion.Local &&
            !IrOperationSites.Label(factory, write.Operation).StartsWith(FreshPrefix);
    }
}
