namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private const int OwnInstructions = MaximumRegionSteps / 4;
    private const int InstructionsPerCall = 6;
    private int _inlinedInstructions;
    private int _inlinedLimit = MaximumRegionSteps - OwnInstructions;
    internal const int SecondPassCopyRoom = MaximumRegionSteps / 4;
    internal int CopyRoom { get; init; } = MaximumRegionSteps;

    private void ReserveOwnInstructions(ControlFlowGraph graph)
    {
        if (_calls == null)
        { return; }
        var calls = TotalLoweringContext.InvocationsIn(graph);
        _inlinedLimit = Math.Min(CopyRoom, MaximumRegionSteps - OwnInstructions - InstructionsPerCall * calls);
    }

    private TotalBodyValue? InlineSourceMember(IOperation invocation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> callArguments, IrBlockId block, int depth, IOperation? assigned = null,
        Func<IrBlockId, IrBlockId>? prelude = null, Func<IrTerm?>? constructedReceiver = null, OperatorOperands operands = default,
        bool opaqueConstructor = false, bool awaited = false, bool projectReferenceReturn = false,
        bool leadingStatic = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var (implementation, receiver) = ExactVirtualTarget(method, instance, invocation is IInvocationOperation call
            ? !call.IsVirtual : instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax);
        var dispatchSlot = implementation == null ? null : method;
        method = implementation ?? method;
        instance = receiver ?? instance;
        var poolMark = _calls?.ExpansionMark() ?? 0;
        if (_calls != null)
        { _calls.CalleeRanOut = false; }
        var bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
            constructedReceiver, operands, dispatchSlot, opaqueConstructor, awaited, expansionFailed: false,
            projectReferenceReturn: projectReferenceReturn, leadingStatic: leadingStatic);
        if (bound != null || _calls == null)
        { return bound; }
        var ranOut = _calls.CalleeRanOut;
        _calls.DiscardExpansion(poolMark);
        bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
            constructedReceiver, operands, dispatchSlot, opaqueConstructor, awaited, expansionFailed: true,
            projectReferenceReturn: projectReferenceReturn, leadingStatic: leadingStatic);
        if (bound == null && (awaited || (method.PartialImplementationPart ?? method).IsAsync) && !ranOut)
        {
            _calls.DiscardExpansion(poolMark);
            bound = BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                constructedReceiver, operands, dispatchSlot, opaqueConstructor, awaited, expansionFailed: true, opaqueTask: true,
                projectReferenceReturn: projectReferenceReturn, leadingStatic: leadingStatic);
        }
        if (bound != null || !ranOut)
        { return bound; }
        _constructionLimitExceeded = true;
        throw new RegionIncompleteException();
    }

    private (RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result, IrInstructionMap Copy) Expand(TotalLoweringContext callee,
        ControlFlowGraph graph, bool externalFilterSearch, ImmutableArray<TotalShadowCallHop> callAncestry)
    {
        using var charge = _calls!.ChargeCallee();
        var key = externalFilterSearch || _captureShadowCallAncestry ? null : callee.ReuseKey();
        var bindings = callee.BindingVariables();
        if (key != null && _calls.Recall(key) is { } kept)
        {
            if ((!kept.Result.IsExact || !HasRoomFor(kept.Result.Program)) && _calls.Spend())
            { return (kept.Lowerer, kept.Result, IrInstructionMap.Identity); }
            if (CalleeCopy.Create(_context.Factory, kept, bindings) is { } copy && _calls.TryCharge(kept))
            { return (kept.Lowerer, kept.Result, copy); }
        }
        var recording = _calls.Record();
        var lowerer = new RoslynTotalProgramLowerer(callee, _cancellationToken, _calls, externalFilterSearch,
            shadowAncestry: callAncestry, captureShadowCallAncestry: _captureShadowCallAncestry)
        {
            StopAtFirstAbstention = true,
            CompactIr = CompactIr
        };
        var start = _context.Factory.Mark();
        var lowered = RemainingStack.Run(() => lowerer.Lower(graph));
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
