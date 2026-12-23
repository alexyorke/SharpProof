namespace SharpProof.Frontend;

// Budget and eligibility for isolated calls (docs/design/lowering-core.md).
// The body being lowered and the callees expanded in it draw on separate
// pools, so no callee can leave the body without the work it needs.
internal sealed partial class TotalSourceCallSession
{
    // Whether a call that can run as an unknown one does, in place of its body.
    internal bool RefusesExpansion { get; private set; }

    // Whether a refusal spares the calls that pass or return what an unknown
    // call describes less well: `in` arguments, ref-like inputs, value tasks
    // and local functions.
    internal bool RefusesOnlyPlainCalls { get; init; }

    // Whether any call that could have run as an unknown one was expanded.
    internal bool BoundExpansion { get; private set; }

    private int _calleeRemaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _total;
    private bool _chargingCallee;

    // Whether work charged to the callees has run out since this was cleared.
    internal bool CalleeRanOut { get; set; }

    private bool SpendTotal(int amount)
    {
        if (!_chargingCallee)
        { return true; }
        // All callee work, given back or not, is bounded, and so is its time.
        if (amount > 4 * BudgetScale * RoslynTotalProgramLowerer.MaximumRegionSteps - _total)
        { return false; }
        _total += amount;
        return true;
    }

    // Gives back the work spent since the mark, when the expansion it paid
    // for produced nothing the caller keeps.
    internal void Refund(BudgetMark mark)
    {
        RepositoryParameterGuard.ThrowIfInvalid(mark.Remaining < 0, nameof(mark));
        cancellationToken.ThrowIfCancellationRequested();
        _remaining = mark.Remaining;
        ConstructionLimitExceeded = mark.Exceeded;
        // An abandoned callee's inventory may have been paid after this mark.
        _capturedStorage.Clear();
    }

    // Until disposed, work is charged to the callees' pool. Only a call the
    // body itself makes switches pools: a callee's own calls are within it.
    internal CalleeCharge ChargeCallee()
    {
        if (_active.Count != 1 || _chargingCallee)
        { return default; }
        _chargingCallee = true;
        var charge = new CalleeCharge(this, _remaining, ConstructionLimitExceeded);
        _remaining = _calleeRemaining;
        ConstructionLimitExceeded = false;
        return charge;
    }

    internal readonly struct CalleeCharge(TotalSourceCallSession? session, int remaining, bool exceeded) : IDisposable
    {
        public void Dispose()
        {
            if (session == null)
            { return; }
            session._chargingCallee = false;
            session.CalleeRanOut |= session.ConstructionLimitExceeded;
            session._calleeRemaining = session._remaining;
            session._remaining = remaining;
            session.ConstructionLimitExceeded = exceeded;
        }
    }

    // What is left for callees, to give back after a discarded expansion.
    internal int ExpansionMark()
    { return _active.Count == 1 && !_chargingCallee ? _calleeRemaining : _remaining; }

    internal void DiscardExpansion(int mark)
    {
        if (_active.Count == 1 && !_chargingCallee)
        { _calleeRemaining = mark; }
        else
        {
            _remaining = mark;
            ConstructionLimitExceeded = false;
        }
        _capturedStorage.Clear();
    }

    // RunsUnexpanded with expansion refused for this one call.
    internal bool RunsUnexpandedAfterFailure(IMethodSymbol method, IOperation operation, TotalLoweringContext caller, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var refused = RefusesExpansion;
        RefusesExpansion = true;
        try
        {
            return RunsUnexpanded(method, operation, caller, instance, arguments, writesReferences, readsReferences, dispatchedReferences);
        }
        finally
        { RefusesExpansion = refused; }
    }
}
