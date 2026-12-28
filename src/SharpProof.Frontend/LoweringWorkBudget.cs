namespace SharpProof.Frontend;

// The work one lowering may spend (docs/design/lowering-core.md). The body
// being lowered and the callees expanded in it draw on separate pools, so no
// callee can leave the body without the work it needs.
internal sealed class LoweringWorkBudget(CancellationToken cancellationToken)
{
    private int _remaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _calleeRemaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _scale = 1;
    private int _total;
    private bool _chargingCallee;

    // How many times the usual budget each pool starts with.
    internal int Scale
    {
        get { return _scale; }
        set { _scale = value; _remaining = _calleeRemaining = checked(RoslynTotalProgramLowerer.MaximumRegionSteps * value); }
    }

    internal bool Exceeded { get; private set; }

    // Whether work charged to the callees has run out since this was cleared.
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
        if (amount < 0 || amount > _remaining || !SpendTotal(amount))
        { _remaining = 0; Exceeded = true; return false; }
        _remaining -= amount;
        return true;
    }

    private bool SpendTotal(int amount)
    {
        if (!_chargingCallee)
        { return true; }
        // All callee work, given back or not, is bounded, and so is its time.
        if (amount > 4 * Scale * RoslynTotalProgramLowerer.MaximumRegionSteps - _total)
        { return false; }
        _total += amount;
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

    // Until disposed, work is charged to the callees' pool.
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
