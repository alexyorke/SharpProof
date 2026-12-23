namespace SharpProof.Frontend;

// The opt-in lowering without whole-body retries (docs/design/lowering-core.md).
internal static partial class RoslynProgramLowering
{
    // Set only by the audit gate, to measure the prototype.
    internal static bool PerCallFallbackByDefault { get; set; }

    private static FrontendProgramLoweringResult LowerPerCall(ControlFlowGraph graph, TotalLoweringContext context,
        Func<CalleeExtension, TotalSourceCallSession> createCalls, bool stopAtFirstAbstention, CancellationToken cancellationToken)
    {
        var calls = createCalls(CalleeExtension.None);
        var lowerer = new RoslynTotalProgramLowerer(context, cancellationToken, calls)
        { StopAtFirstAbstention = stopAtFirstAbstention };
        var result = lowerer.Lower(graph);
        if (lowerer.FirstAbstention is { RanOut: false })
        { context.FirstAbstentionObserver?.Invoke(result.Abstentions[0]); }
        // What an expanded callee leaves in the body can stop it later, or
        // leave it without room under the instruction limit, which no single
        // call can foresee. One more pass then expands no source callee that
        // can run unexpanded, and copies only small ones.
        if (result.IsExact || !result.ConstructionLimitExceeded &&
            (calls.BoundExtensions & TotalSourceCallSession.EveryExpansion) == CalleeExtension.None)
        { return result; }
        var unexpanded = new RoslynTotalProgramLowerer(context, cancellationToken, createCalls(TotalSourceCallSession.EveryExpansion))
        { StopAtFirstAbstention = true, CopyRoom = RoslynTotalProgramLowerer.SecondPassCopyRoom }.Lower(graph);
        return unexpanded.IsExact ? unexpanded : result;
    }
}
