namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _storeTargetCaptures;
    private Dictionary<CaptureId, IPropertyReferenceOperation>? _propertyCaptures;
    private Dictionary<CaptureId, IArrayElementReferenceOperation>? _arrayElementCaptures;

    // Roslyn captures the target of an assignment whose right-hand side
    // branches, so the target is settled before the branches run. A capture
    // that only ever stands for such a target never reads its location.
    // `a ??= b` also reads the target, once, in the capture it makes of the
    // value it tests for null. That read directly follows the capture of the
    // target, with nothing between that could change the location, so it
    // reads where C# does.
    internal void TrackStoreTargetCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        var targets = FactsOf(graph).StoreTargets;
        if (targets.IsEmpty)
        { return; }
        var captures = _storeTargetCaptures ??= [];
        foreach (var id in targets)
        { captures.Add(id); }
    }

    private static ImmutableArray<CaptureId> StoreTargetCapturesOf(ControlFlowGraph graph)
    {
        HashSet<CaptureId>? stored = null;
        HashSet<CaptureId>? otherwise = null;
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            { Scan(block, root); }
            if (block.BranchValue is { } branch)
            { Scan(block, branch); }
        }
        if (stored == null || stored.Count == 0)
        { return []; }
        var result = ImmutableArray.CreateBuilder<CaptureId>();
        foreach (var id in stored)
        {
            if (otherwise == null || !otherwise.Contains(id))
            { result.Add(id); }
        }
        return result.ToImmutable();

        void Scan(BasicBlock block, IOperation root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                if (node is not IFlowCaptureReferenceOperation reference)
                { continue; }
                if (reference.Parent is ISimpleAssignmentOperation { IsRef: false } assignment && assignment.Target == reference)
                { (stored ??= []).Add(reference.Id); }
                else if (!(reference.Parent is IFlowCaptureOperation copy && copy.Value == reference && FollowsCapture(block, copy, reference.Id)))
                { (otherwise ??= []).Add(reference.Id); }
            }
        }
    }

    // Whether `copy` is the statement right after the one that captured `id`:
    // the next in its block, or the first of a block that only that statement's
    // block, ending at it and falling through, leads to.
    private static bool FollowsCapture(BasicBlock block, IFlowCaptureOperation copy, CaptureId id /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */)
    {
        var index = block.Operations.IndexOf(copy);
        if (index > 0)
        { return block.Operations[index - 1] is IFlowCaptureOperation previous && previous.Id.Equals(id); }
        return index == 0 && block.Predecessors is { Length: 1 } predecessors &&
            predecessors[0] is { Source: { ConditionalSuccessor: null, BranchValue: null } source, Semantics: ControlFlowBranchSemantics.Regular } &&
            source.FallThroughSuccessor?.Destination == block && !source.Operations.IsEmpty &&
            source.Operations[source.Operations.Length - 1] is IFlowCaptureOperation last && last.Id.Equals(id);
    }

    internal bool IsStoreTargetCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */)
    { return _storeTargetCaptures != null && _storeTargetCaptures.Contains(capture); }

    internal void RecordPropertyCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, IPropertyReferenceOperation property)
    { property = RepositoryParameterGuard.NotNull(property, nameof(property)); (_propertyCaptures ??= [])[capture] = property; }

    internal void RecordArrayElementCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, IArrayElementReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        (_arrayElementCaptures ??= [])[capture] = element;
    }

    internal IArrayElementReferenceOperation? CapturedArrayElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _arrayElementCaptures != null &&
            _arrayElementCaptures.TryGetValue(reference.Id, out var element) ? element : null;
    }

    // The value a store receiver held where its statement evaluated it, by
    // the operation that names the receiver.
    private Dictionary<IOperation, IrTerm>? _pinnedOperands;

    internal void PinOperand(IOperation operand, IrTerm value)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        (_pinnedOperands ??= [])[operand] = value;
    }

    // A body lowers more than once over the same operations, and a value
    // pinned in an earlier lowering names a temporary the later one never set.
    internal void ReleaseOperand(IOperation operand)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        _pinnedOperands?.Remove(operand);
    }

    internal IrTerm? PinnedOperand(IOperation operand)
    { return _pinnedOperands != null && _pinnedOperands.Count != 0 && _pinnedOperands.TryGetValue(operand, out var value) ? value : null; }

    internal IPropertyReferenceOperation? CapturedProperty(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _propertyCaptures != null && _propertyCaptures.TryGetValue(reference.Id, out var property) ? property : null;
    }
}
