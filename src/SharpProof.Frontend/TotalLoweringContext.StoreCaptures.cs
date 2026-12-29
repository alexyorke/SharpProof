namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _storeTargetCaptures;
    private Dictionary<CaptureId, IPropertyReferenceOperation>? _propertyCaptures;
    private Dictionary<CaptureId, IArrayElementReferenceOperation>? _arrayElementCaptures;
    private Dictionary<CaptureId, ILocalSymbol>? _refLocalCaptures;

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

    private static bool FollowsCapture(BasicBlock block, IFlowCaptureOperation copy, CaptureId id)
    {
        var index = block.Operations.IndexOf(copy);
        if (index > 0)
        { return block.Operations[index - 1] is IFlowCaptureOperation previous && previous.Id.Equals(id); }
        return index == 0 && block.Predecessors is { Length: 1 } predecessors &&
            predecessors[0] is { Source: { ConditionalSuccessor: null, BranchValue: null } source, Semantics: ControlFlowBranchSemantics.Regular } &&
            source.FallThroughSuccessor?.Destination == block && !source.Operations.IsEmpty &&
            source.Operations[source.Operations.Length - 1] is IFlowCaptureOperation last && last.Id.Equals(id);
    }

    internal bool IsStoreTargetCapture(CaptureId capture)
    { return _storeTargetCaptures != null && _storeTargetCaptures.Contains(capture); }

    internal void RecordPropertyCapture(CaptureId capture, IPropertyReferenceOperation property)
    { property = RepositoryParameterGuard.NotNull(property, nameof(property)); (_propertyCaptures ??= [])[capture] = property; }

    internal void RecordArrayElementCapture(CaptureId capture, IArrayElementReferenceOperation element)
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

    private Dictionary<IOperation, IrTerm>? _pinnedOperands;

    internal void PinOperand(IOperation operand, IrTerm value)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        (_pinnedOperands ??= [])[operand] = value;
    }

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

    internal void RecordRefLocalCapture(CaptureId capture, ILocalSymbol local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        (_refLocalCaptures ??= [])[capture] = local;
    }

    internal ILocalSymbol? CapturedRefLocal(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _refLocalCaptures != null && _refLocalCaptures.TryGetValue(reference.Id, out var local) ? local : null;
    }
}
