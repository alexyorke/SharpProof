namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private readonly ImmutableHashSet<CaptureId>.Builder _storeTargetCaptures = ImmutableHashSet.CreateBuilder<CaptureId>();
    private readonly ImmutableDictionary<CaptureId, IPropertyReferenceOperation>.Builder _propertyCaptures =
        ImmutableDictionary.CreateBuilder<CaptureId, IPropertyReferenceOperation>();

    // Roslyn captures the target of an assignment whose right-hand side
    // branches, so the target is settled before the branches run. A capture
    // that only ever stands for such a target never reads its location.
    internal void TrackStoreTargetCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        var stored = ImmutableHashSet.CreateBuilder<CaptureId>();
        var otherwise = ImmutableHashSet.CreateBuilder<CaptureId>();
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations.Concat(block.BranchValue is { } branch ? ImmutableArray.Create(branch) : ImmutableArray<IOperation>.Empty))
            {
                foreach (var reference in root.DescendantsAndSelf().OfType<IFlowCaptureReferenceOperation>())
                {
                    if (reference.Parent is ISimpleAssignmentOperation { IsRef: false } assignment && assignment.Target == reference)
                    { stored.Add(reference.Id); }
                    else
                    { otherwise.Add(reference.Id); }
                }
            }
        }
        foreach (var id in stored.Where(id => !otherwise.Contains(id)))
        { _storeTargetCaptures.Add(id); }
    }

    internal bool IsStoreTargetCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */)
    { return _storeTargetCaptures.Contains(capture); }

    internal void RecordPropertyCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, IPropertyReferenceOperation property)
    { property = RepositoryParameterGuard.NotNull(property, nameof(property)); _propertyCaptures[capture] = property; }

    // The value a store receiver held where its statement evaluated it, by
    // the operation that names the receiver.
    private readonly Dictionary<IOperation, IrTerm> _pinnedOperands = new();

    internal void PinOperand(IOperation operand, IrTerm value)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        _pinnedOperands[operand] = value;
    }

    // A body lowers more than once over the same operations, and a value
    // pinned in an earlier lowering names a temporary the later one never set.
    internal void ReleaseOperand(IOperation operand)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        _pinnedOperands.Remove(operand);
    }

    internal IrTerm? PinnedOperand(IOperation operand)
    { return _pinnedOperands.Count != 0 && _pinnedOperands.TryGetValue(operand, out var value) ? value : null; }

    internal IPropertyReferenceOperation? CapturedProperty(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _propertyCaptures.TryGetValue(reference.Id, out var property) ? property : null;
    }
}
