namespace SharpProof.Ir;

internal static class IrWriteSites
{
    private const string FreshPrefix = "FreshWrite@";
    private const string ConstructorPrefix = "ConstructorWrite@";
    private const string LoopCellPrefix = "LoopCell@";

    internal static IrOperationLabel Fresh(int position)
    {
        return new(FreshPrefix, position);
    }

    internal static IrOperationLabel ConstructorReceiver(int position)
    {
        return new(ConstructorPrefix, position);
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

    internal static bool IsMayBeFresh(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return IrOperationSites.Label(factory, write.Operation).StartsWith(ConstructorPrefix);
    }

    internal static bool IsObservable(IrFactory factory, IrWriteInstruction write)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        write = RepositoryParameterGuard.NotNull(write, nameof(write));
        return write.Region != IrWriteRegion.Local &&
            !IrOperationSites.Label(factory, write.Operation).StartsWith(FreshPrefix);
    }
}
