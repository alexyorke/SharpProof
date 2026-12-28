using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

// Budget and eligibility for isolated calls (docs/design/lowering-core.md).
// The body being lowered and the callees expanded in it draw on separate
// pools, so no callee can leave the body without the work it needs.
internal sealed partial class TotalSourceCallSession
{
    private readonly struct UnlowerableKey(IMethodSymbol method, int flags, bool hasReceiver)
    {
        internal IMethodSymbol Method { get; } = ArgumentNullGuard.NotNull(method, nameof(method));
        internal int Flags { get; } = flags;
        internal bool HasReceiver { get; } = hasReceiver;
    }

    private sealed class UnlowerableKeyComparer : IEqualityComparer<UnlowerableKey>
    {
        internal static readonly UnlowerableKeyComparer Instance = new();

        public bool Equals(UnlowerableKey x, UnlowerableKey y)
        {
            return x.Flags == y.Flags && x.HasReceiver == y.HasReceiver &&
                SymbolEqualityComparer.Default.Equals(x.Method, y.Method);
        }

        public int GetHashCode(UnlowerableKey obj)
        {
            RepositoryParameterGuard.RequireInitialized(obj.Method is null, nameof(obj), "Key must be initialized.");
            unchecked
            {
                var hash = SymbolEqualityComparer.Default.GetHashCode(obj.Method);
                hash = (hash * 397) ^ obj.Flags;
                return (hash * 397) ^ (obj.HasReceiver ? 1 : 0);
            }
        }
    }

    private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<UnlowerableKey, byte>> s_knownUnlowerable = new();

    // Whether a callee expansion hit an active recursion cycle or depth limit.
    internal bool SawActiveRecursion { get; set; }

    internal int TotalSpent => _budget.TotalSpent;

    internal void RestoreTotalSpent(int total)
    { _budget.RestoreTotal(total); }

    private int SessionUnlowerableFlags()
    {
        return (OpaqueCalls ? 1 << 0 : 0) |
            (UnknownInitializerCalls ? 1 << 1 : 0) |
            (RefusesExpansion ? 1 << 2 : 0) |
            (RefusesOnlyPlainCalls ? 1 << 3 : 0) |
            (ApproximateElementReads ? 1 << 4 : 0) |
            (PinElementReads ? 1 << 5 : 0) |
            (CaptureResourceLoopEntries ? 1 << 6 : 0) |
            (MetadataRequiresEnabled ? 1 << 7 : 0) |
            (resolveIl != null ? 1 << 8 : 0) |
            (resolveScalarModel != null ? 1 << 9 : 0) |
            (OpaqueEffects != null ? 1 << 10 : 0) |
            (prepareMetadataCallee != null ? 1 << 11 : 0) |
            (Root?.MethodKind == MethodKind.AnonymousFunction ? 1 << 12 : 0);
    }

    internal bool IsKnownUnlowerable(
        IMethodSymbol method,
        bool /* SPINT001: all values valid - distinguishes receiver presence */ hasReceiver)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return OpaqueCalls && s_knownUnlowerable.TryGetValue(_compilation, out var map) &&
            map.ContainsKey(new UnlowerableKey(method, SessionUnlowerableFlags(), hasReceiver));
    }

    internal void MarkKnownUnlowerable(
        IMethodSymbol method,
        bool /* SPINT001: all values valid - distinguishes receiver presence */ hasReceiver)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var map = s_knownUnlowerable.GetValue(_compilation, static _ => new ConcurrentDictionary<UnlowerableKey, byte>(UnlowerableKeyComparer.Instance));
        map[new UnlowerableKey(method, SessionUnlowerableFlags(), hasReceiver)] = 0;
    }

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
    { return _budget.ChargeCallee(atBody: _active.Count == 1); }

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
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences,
        bool opaqueTask = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var refused = RefusesExpansion;
        RefusesExpansion = true;
        try
        {
            return RunsUnexpanded(method, operation, caller, instance, arguments, writesReferences, readsReferences, dispatchedReferences, opaqueTask);
        }
        finally
        { RefusesExpansion = refused; }
    }
}
