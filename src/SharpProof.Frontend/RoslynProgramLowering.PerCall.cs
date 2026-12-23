namespace SharpProof.Frontend;

// The opt-in lowering without whole-body retries (docs/design/lowering-core.md).
internal static partial class RoslynProgramLowering
{
    // Set only by the audit gate, to measure the prototype.
    internal static bool PerCallFallbackByDefault { get; set; }

    private static FrontendProgramLoweringResult LowerPerCall(ControlFlowGraph graph, TotalLoweringContext context,
        TotalSourceCallSession calls, bool stopAtFirstAbstention, CancellationToken cancellationToken)
    {
        var lowerer = new RoslynTotalProgramLowerer(context, cancellationToken, calls) { StopAtFirstAbstention = stopAtFirstAbstention };
        var result = lowerer.Lower(graph);
        if (lowerer.FirstAbstention is { RanOut: false })
        { context.FirstAbstentionObserver?.Invoke(result.Abstentions[0]); }
        return result;
    }
}
