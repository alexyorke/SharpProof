namespace SharpProof.Frontend;

// Budget and eligibility for isolated calls (docs/design/lowering-core.md).
// The body being lowered and the callees expanded in it draw on separate
// pools, so no callee can leave the body without the work it needs.
internal sealed partial class TotalSourceCallSession
{
    private const int CalleeSteps = 8 * RoslynTotalProgramLowerer.MaximumRegionSteps;
    // The features that refusing runs a call as an unknown one.
    internal const CalleeExtension EveryExpansion = CalleeExtension.ExpandedCallee | CalleeExtension.ExpandedReferenceCallee |
        CalleeExtension.ExpandedReadOnlyCallee | CalleeExtension.ExpandedRefLikeCallee | CalleeExtension.ExpandedValueTaskCallee |
        CalleeExtension.ExpandedAwaitedCallee | CalleeExtension.ExpandedLocalFunction | CalleeExtension.ExpandedParamsCallee;

    // All callee work, given back or not. It bounds the time one lowering can take.
    private const int TotalSteps = 4 * CalleeSteps;
    private int _calleeRemaining = CalleeSteps;
    private int _total;
    private bool _chargingCallee;

    internal bool IsolatesCalls { get; private init; }

    // Whether work charged to the callees has run out since this was cleared.
    internal bool CalleeRanOut { get; set; }

    private bool SpendTotal(int amount)
    {
        if (!_chargingCallee)
        { return true; }
        if (amount > TotalSteps - _total)
        { return false; }
        _total += amount;
        return true;
    }

    private bool Refund(BudgetMark mark)
    {
        _remaining = mark.Remaining;
        ConstructionLimitExceeded = mark.Exceeded;
        // An abandoned callee's inventory may have been paid after this mark.
        _capturedStorage.Clear();
        return true;
    }

    // Until disposed, work is charged to the callees' pool. Only a call the
    // body itself makes switches pools: a callee's own calls are within it.
    internal CalleeCharge ChargeCallee()
    {
        if (!IsolatesCalls || _active.Count != 1 || _chargingCallee)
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
    { return IsolatesCalls && _active.Count == 1 && !_chargingCallee ? _calleeRemaining : _remaining; }

    internal void DiscardExpansion(int mark)
    {
        if (!IsolatesCalls)
        { return; }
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
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences, bool awaited)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var refused = RefusedExtensions;
        RefusedExtensions = refused | EveryExpansion;
        try
        {
            return RunsUnexpanded(method, operation, caller, instance, arguments, writesReferences, readsReferences, dispatchedReferences, awaited);
        }
        finally
        { RefusedExtensions = refused; }
    }
}
