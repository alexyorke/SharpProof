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

    internal static string Fresh(int position)
    {
        return FreshPrefix + position.ToString(CultureInfo.InvariantCulture);
    }

    internal static string LoopCell(int block)
    {
        return LoopCellPrefix + block.ToString(CultureInfo.InvariantCulture);
    }

    internal static bool IsLoopCell(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return IrOperationSites.Describe(factory, write.Operation).StartsWith(LoopCellPrefix, StringComparison.Ordinal);
    }

    internal static bool IsObservable(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return write.Region != IrWriteRegion.Local &&
            !IrOperationSites.Describe(factory, write.Operation).StartsWith(FreshPrefix, StringComparison.Ordinal);
    }
}
