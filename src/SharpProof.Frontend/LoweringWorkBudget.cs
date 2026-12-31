namespace SharpProof.Frontend;

internal sealed class LoweringWorkBudget(CancellationToken cancellationToken)
{
    private int _remaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _calleeRemaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _scale = 1;
    private int _total;
    private bool _chargingCallee;
    private int _lowest = int.MaxValue;

    internal int Refusals { get; private set; }

    internal int Scale
    {
        get { return _scale; }
        set { _scale = value; _remaining = _calleeRemaining = checked(RoslynTotalProgramLowerer.MaximumRegionSteps * value); }
    }

    internal bool Exceeded { get; private set; }

    internal bool CalleeRanOut { get; set; }

    internal int TotalSpent => _total;

    internal void RestoreTotal(int total)
    {
        RepositoryParameterGuard.ThrowIfInvalid(total < 0 || total > _total, nameof(total));
        _total = total;
    }

    internal bool Spend(int amount)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LoweringWorkCollector.Current?.AddSpend(amount);
        if (amount < 0 || amount > _remaining || !SpendTotal(amount))
        { _remaining = 0; Exceeded = true; Refusals++; return false; }
        _remaining -= amount;
        _lowest = Math.Min(_lowest, _remaining);
        return true;
    }

    private bool SpendTotal(int amount)
    {
        if (!_chargingCallee)
        { return true; }
        if (amount > 4 * Scale * RoslynTotalProgramLowerer.MaximumRegionSteps - _total)
        { return false; }
        _total += amount;
        return true;
    }

    internal Recording Record()
    {
        var recording = new Recording(_remaining, _lowest, _total);
        _lowest = _remaining;
        return recording;
    }

    internal Cost Measure(Recording recording)
    {
        var cost = new Cost(recording.Remaining - _remaining, recording.Remaining - _lowest, _total - recording.Total);
        _lowest = Math.Min(recording.Lowest, _lowest);
        return cost;
    }

    internal bool TryCharge(Cost cost)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cost.Peak > _remaining || _chargingCallee && cost.Total > 4 * Scale * RoslynTotalProgramLowerer.MaximumRegionSteps - _total)
        { return false; }
        _lowest = Math.Min(_lowest, _remaining - cost.Peak);
        _remaining -= cost.Spent;
        if (_chargingCallee)
        { _total += cost.Total; }
        return true;
    }

    internal Snapshot Mark()
    { return new(_remaining, Exceeded); }

    internal void Refund(Snapshot mark)
    {
        RepositoryParameterGuard.ThrowIfInvalid(mark.Remaining < 0, nameof(mark));
        cancellationToken.ThrowIfCancellationRequested();
        _remaining = mark.Remaining;
        Exceeded = mark.Exceeded;
    }

    internal CalleeCharge ChargeCallee(bool atBody)
    {
        if (!atBody || _chargingCallee)
        { return default; }
        _chargingCallee = true;
        var charge = new CalleeCharge(this, _remaining, Exceeded);
        _remaining = _calleeRemaining;
        Exceeded = false;
        return charge;
    }

    internal int ExpansionMark(bool atBody)
    { return atBody && !_chargingCallee ? _calleeRemaining : _remaining; }

    internal void DiscardExpansion(int mark, bool atBody)
    {
        if (atBody && !_chargingCallee)
        { _calleeRemaining = mark; }
        else
        {
            _remaining = mark;
            Exceeded = false;
        }
    }

    internal readonly record struct Recording(int Remaining, int Lowest, int Total);

    internal readonly record struct Cost(int Spent, int Peak, int Total);

    internal readonly struct Snapshot(int remaining, bool exceeded)
    {
        internal int Remaining { get; } = remaining;
        internal bool Exceeded { get; } = exceeded;
    }

    internal readonly struct CalleeCharge(LoweringWorkBudget? budget, int remaining, bool exceeded) : IDisposable
    {
        public void Dispose()
        {
            if (budget == null)
            { return; }
            budget._chargingCallee = false;
            budget.CalleeRanOut |= budget.Exceeded;
            budget._calleeRemaining = budget._remaining;
            budget._remaining = remaining;
            budget.Exceeded = exceeded;
        }
    }
}
