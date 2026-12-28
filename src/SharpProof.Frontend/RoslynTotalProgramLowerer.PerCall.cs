namespace SharpProof.Frontend;

// Expansion of one isolated call (docs/design/lowering-core.md).
internal sealed partial class RoslynTotalProgramLowerer
{
    // Callees may copy into a program what MaximumRegionSteps leaves after the
    // body's own instructions, which are estimated by its calls: each may run
    // as an unknown call.
    private const int OwnInstructions = MaximumRegionSteps / 4;
    private const int InstructionsPerCall = 6;
    private int _inlinedInstructions;
    private int _inlinedLimit = MaximumRegionSteps - OwnInstructions;
    // What a second pass may copy, after the first overflowed: a copy can grow
    // past its callee's size, by the caller's dispatch at each throw.
    internal const int SecondPassCopyRoom = MaximumRegionSteps / 4;
    // A third pass copies only what cannot run unexpanded: a body's own
    // instructions can leave less room than the estimate.
    internal int CopyRoom { get; init; } = MaximumRegionSteps;

    private void ReserveOwnInstructions(ControlFlowGraph graph)
    {
        if (_calls == null)
        { return; }
        var calls = TotalLoweringContext.InvocationsIn(graph);
        _inlinedLimit = Math.Min(CopyRoom, MaximumRegionSteps - OwnInstructions - InstructionsPerCall * calls);
    }

    // A call whose expansion cannot be bound or does not lower is bound once
    // more as an unknown call.
    private TotalBodyValue? InlineSourceMember(IOperation invocation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> callArguments, IrBlockId block, int depth, IOperation? assigned = null,
        Func<IrBlockId, IrBlockId>? prelude = null, Func<IrTerm?>? constructedReceiver = null, ImmutableArray<IOperation> operands = default,
        bool exactTarget = false, bool opaqueConstructor = false, bool awaited = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var poolMark = _calls?.ExpansionMark() ?? 0;
        if (_calls != null)
        { _calls.CalleeRanOut = false; }
        var bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
            constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: false);
        if (bound != null || _calls == null)
        { return bound; }
        var ranOut = _calls.CalleeRanOut;
        _calls.DiscardExpansion(poolMark);
        bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
            constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true);
        // An awaited Task callee whose frame cannot be prepared, such as a
        // recursive one, runs as an unknown call whose task is awaited as one.
        // A trial expansion that fails is handled where it is made, and a call
        // that ran out of work is left for a later pass to expand.
        if (bound == null && awaited && !ranOut)
        {
            _calls.DiscardExpansion(poolMark);
            bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true, opaqueTask: true);
        }
        // A call that found no work to expand and cannot run unexpanded ends
        // the lowering as one out of work does.
        if (bound != null || !ranOut)
        { return bound; }
        _constructionLimitExceeded = true;
        throw new RegionIncompleteException();
    }

    // Lowers a callee into its own builder, which the caller may discard, or
    // copies the translation an earlier call of it made.
    private (RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result, IrInstructionMap Copy) Expand(TotalLoweringContext callee,
        ControlFlowGraph graph, bool externalFilterSearch, ImmutableArray<TotalShadowCallHop> callAncestry)
    {
        using var charge = _calls!.ChargeCallee();
        var key = externalFilterSearch || _captureShadowCallAncestry ? null : callee.ReuseKey();
        var bindings = callee.BindingVariables();
        if (key != null && _calls.Recall(key) is { } kept &&
            CalleeCopy.Create(_context.Factory, kept, bindings) is { } copy && _calls.TryCharge(kept))
        { return (kept.Lowerer, kept.Result, copy); }
        var recording = _calls.Record();
        var lowerer = new RoslynTotalProgramLowerer(callee, _cancellationToken, _calls, externalFilterSearch,
            shadowAncestry: callAncestry, captureShadowCallAncestry: _captureShadowCallAncestry)
        {
            // An inexact callee is discarded whole.
            StopAtFirstAbstention = true
        };
        var start = _context.Factory.Mark();
        var lowered = lowerer.Lower(graph);
        _calls.Finish(recording, key, lowerer, lowered, callee, bindings, start);
        return (lowerer, lowered, IrInstructionMap.Identity);
    }

    private bool HasRoomFor(IrProgram program)
    {
        return program.Blocks.Sum(static block => block.Instructions.Length) <= _inlinedLimit - _inlinedInstructions;
    }

    private bool SpendOnCallee(int amount)
    {
        using var charge = _calls!.ChargeCallee();
        return _calls.Spend(amount);
    }
}
