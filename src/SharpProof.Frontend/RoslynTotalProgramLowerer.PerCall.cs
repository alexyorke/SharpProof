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

    private void ReserveOwnInstructions(ControlFlowGraph graph)
    {
        if (_calls is not { IsolatesCalls: true })
        { return; }
        var calls = graph.Blocks.SelectMany(static block => block.BranchValue is { } value ? block.Operations.Add(value) : block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf()).OfType<IInvocationOperation>().Count();
        _inlinedLimit = MaximumRegionSteps - OwnInstructions - InstructionsPerCall * calls;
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
        var bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
            constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: false);
        if (bound != null || _calls is not { IsolatesCalls: true })
        { return bound; }
        _calls.DiscardExpansion(poolMark);
        return BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true);
    }

    // Lowers a callee into its own builder, which the caller may discard.
    private (RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result) Expand(TotalLoweringContext callee,
        ControlFlowGraph graph, bool externalFilterSearch, ImmutableArray<TotalShadowCallHop> callAncestry)
    {
        var lowerer = new RoslynTotalProgramLowerer(callee, _cancellationToken, _calls, externalFilterSearch,
            shadowAncestry: callAncestry, captureShadowCallAncestry: _captureShadowCallAncestry)
        {
            // An inexact callee is discarded whole.
            StopAtFirstAbstention = _calls!.IsolatesCalls
        };
        using var charge = _calls.ChargeCallee();
        return (lowerer, lowerer.Lower(graph));
    }

    private bool HasRoomFor(IrProgram program)
    {
        return !_calls!.IsolatesCalls ||
            program.Blocks.Sum(static block => block.Instructions.Length) <= _inlinedLimit - _inlinedInstructions;
    }

    private bool SpendOnCallee(int amount)
    {
        using var charge = _calls!.ChargeCallee();
        return _calls.Spend(amount);
    }
}
