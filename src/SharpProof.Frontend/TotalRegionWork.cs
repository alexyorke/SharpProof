namespace SharpProof.Frontend;

internal sealed class TotalRegionWork(CancellationToken cancellationToken, TotalSourceCallSession? calls = null)
{
    private int _remaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    internal bool ConstructionLimitExceeded { get; private set; }

    internal void Spend()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (calls == null)
        { LoweringWorkCollector.Current?.AddSpend(1); }
        if (calls != null ? !calls.Spend() : --_remaining < 0)
        {
            ConstructionLimitExceeded = true;
            throw new RoslynTotalProgramLowerer.RegionIncompleteException();
        }
    }
}
