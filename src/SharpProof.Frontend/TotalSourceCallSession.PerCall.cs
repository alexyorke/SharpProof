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

    // Whether work charged to the callees has run out since this was cleared.
    internal bool CalleeRanOut
    {
        get { return _budget.CalleeRanOut; }
        set { _budget.CalleeRanOut = value; }
    }

    // Gives back the work spent since the mark, when the expansion it paid
    // for produced nothing the caller keeps.
    internal void Refund(LoweringWorkBudget.Snapshot mark)
    {
        RepositoryParameterGuard.ThrowIfInvalid(mark.Remaining < 0, nameof(mark));
        _budget.Refund(mark);
        // An abandoned callee's inventory may have been paid after this mark.
        _capturedStorage.Clear();
    }

    // Only a call the body itself makes switches pools: a callee's own calls
    // are within it.
    internal LoweringWorkBudget.CalleeCharge ChargeCallee()
    { return _active.Count == 1 ? _budget.ChargeCallee() : default; }

    // What is left for callees, to give back after a discarded expansion.
    internal int ExpansionMark()
    { return _budget.ExpansionMark(atBody: _active.Count == 1); }

    internal void DiscardExpansion(int mark)
    {
        _budget.DiscardExpansion(mark, atBody: _active.Count == 1);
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
