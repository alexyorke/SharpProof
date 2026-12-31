namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _storeTargetCaptures;
    private HashSet<CaptureId>? _compoundTargetCaptures;
    private HashSet<CaptureId>? _dynamicReferenceCaptures;
    private HashSet<CaptureId>? _referenceReturnCaptures;
    // One store for all typed flow-capture targets (property, array element,
    // ref local, field). Record sites in RoslynTotalProgramLowerer assign each
    // capture id exactly one kind by disjoint value pattern, so a typed getter
    // returning null on kind mismatch matches the former per-kind dictionaries.
    private Dictionary<CaptureId, IOperation>? _capturedStores;

    internal void TrackReferenceReturnCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (!ProjectsReferenceAddress)
        { return; }
        HashSet<CaptureId>? candidates = null;
        HashSet<CaptureId>? nonAddress = null;
        List<(CaptureId Target, CaptureId Source)>? chains = null;
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            {
                if (root is IFlowCaptureOperation capture &&
                    UnwrapReferenceCapture(capture.Value) is { } chained)
                {
                    (chains ??= []).Add((capture.Id, chained.Id));
                    ScanNonReference(capture.Value, chained);
                    continue;
                }
                ScanNonReference(root, null);
            }
            if (block.BranchValue is { } branch)
            {
                if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return &&
                    UnwrapReferenceCapture(branch) is { } returned)
                {
                    (candidates ??= []).Add(returned.Id);
                    ScanNonReference(branch, returned);
                }
                else
                { ScanNonReference(branch, null); }
            }
        }
        if (candidates == null || candidates.Count == 0)
        { return; }
        if (chains != null)
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var (target, source) in chains)
                {
                    if (candidates.Contains(target) && candidates.Add(source))
                    { changed = true; }
                }
            }
            foreach (var (target, source) in chains)
            {
                if (!candidates.Contains(target))
                { (nonAddress ??= []).Add(source); }
            }
        }
        foreach (var id in candidates)
        {
            if (nonAddress == null || !nonAddress.Contains(id))
            { (_referenceReturnCaptures ??= []).Add(id); }
        }

        static IFlowCaptureReferenceOperation? UnwrapReferenceCapture(IOperation operation)
        {
            while (true)
            {
                switch (operation)
                {
                    case IParenthesizedOperation parenthesized:
                        operation = parenthesized.Operand;
                        break;
                    case IConversionOperation { OperatorMethod: null, Conversion.IsIdentity: true } conversion:
                        operation = conversion.Operand;
                        break;
                    case IFieldReferenceOperation { Field.IsStatic: false, Field.ContainingType.IsValueType: true, Instance: { } instance }:
                        operation = instance;
                        break;
                    case IFlowCaptureReferenceOperation reference:
                        return reference;
                    default:
                        return null;
                }
            }
        }

        void ScanNonReference(IOperation root, IFlowCaptureReferenceOperation? allowed)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                if (node is IFlowCaptureReferenceOperation reference && !ReferenceEquals(reference, allowed))
                { (nonAddress ??= []).Add(reference.Id); }
            }
        }
    }

    internal bool IsReferenceReturnCapture(CaptureId capture)
    { return _referenceReturnCaptures != null && _referenceReturnCaptures.Contains(capture); }

    internal void TrackStoreTargetCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        var (simple, compound, dynamicReferences) = FactsOf(graph).StoreTargets;
        if (!simple.IsEmpty)
        { (_storeTargetCaptures ??= []).UnionWith(simple); }
        if (!compound.IsEmpty)
        { (_compoundTargetCaptures ??= []).UnionWith(compound); }
        if (!dynamicReferences.IsEmpty)
        { (_dynamicReferenceCaptures ??= []).UnionWith(dynamicReferences); }
    }

    internal bool IsDynamicReferenceCapture(CaptureId id)
    { return _dynamicReferenceCaptures?.Contains(id) == true; }

    private static (ImmutableArray<CaptureId> Simple, ImmutableArray<CaptureId> Compound, ImmutableArray<CaptureId> DynamicReferences)
        StoreTargetCapturesOf(ControlFlowGraph graph)
    {
        HashSet<CaptureId>? stored = null;
        HashSet<CaptureId>? compounded = null;
        HashSet<CaptureId>? dynamicReferences = null;
        HashSet<CaptureId>? otherwise = null;
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            { Scan(block, root); }
            if (block.BranchValue is { } branch)
            { Scan(block, branch); }
        }
        return (Exclusive(stored, compounded), Exclusive(compounded, stored), Exclusive(dynamicReferences, null));

        ImmutableArray<CaptureId> Exclusive(HashSet<CaptureId>? targets, HashSet<CaptureId>? other)
        {
            if (targets == null)
            { return []; }
            var result = ImmutableArray.CreateBuilder<CaptureId>();
            foreach (var id in targets)
            {
                if (otherwise?.Contains(id) != true && other?.Contains(id) != true)
                { result.Add(id); }
            }
            return result.ToImmutable();
        }

        void Scan(BasicBlock block, IOperation root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                if (node is not IFlowCaptureReferenceOperation reference)
                { continue; }
                if (IsDynamicReferenceArgument(reference))
                { (dynamicReferences ??= []).Add(reference.Id); }
                else if (reference.Parent is ISimpleAssignmentOperation { IsRef: false } assignment && assignment.Target == reference)
                { (stored ??= []).Add(reference.Id); }
                else if (reference.Parent is ICompoundAssignmentOperation compound && compound.Target == reference)
                { (compounded ??= []).Add(reference.Id); }
                else if (!(reference.Parent is IFlowCaptureOperation copy && copy.Value == reference && FollowsCapture(block, copy, reference.Id)))
                { (otherwise ??= []).Add(reference.Id); }
            }
        }
    }

    internal static RefKind? DynamicArgumentRefKind(IOperation operation, int index)
    {
        return operation switch
        {
            IDynamicInvocationOperation invocation => invocation.GetArgumentRefKind(index),
            IDynamicObjectCreationOperation creation => creation.GetArgumentRefKind(index),
            _ => null
        };
    }

    private static bool IsDynamicReferenceArgument(IOperation operation)
    {
        var index = operation.Parent switch
        {
            IDynamicInvocationOperation invocation => invocation.Arguments.IndexOf(operation),
            IDynamicObjectCreationOperation creation => creation.Arguments.IndexOf(operation),
            _ => -1
        };
        return index >= 0 && DynamicArgumentRefKind(operation.Parent!, index) is RefKind.Ref or RefKind.Out;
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

    internal bool IsCompoundTargetCapture(CaptureId capture)
    { return _compoundTargetCaptures?.Contains(capture) == true; }

    private void RecordCaptureStore(CaptureId capture, IOperation value)
    { (_capturedStores ??= [])[capture] = value; }

    private TOperation? CapturedStore<TOperation>(IOperation operation) where TOperation : class, IOperation
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _capturedStores != null &&
            _capturedStores.TryGetValue(reference.Id, out var captured) ? captured as TOperation : null;
    }

    internal void RecordPropertyCapture(CaptureId capture, IPropertyReferenceOperation property)
    { property = RepositoryParameterGuard.NotNull(property, nameof(property)); RecordCaptureStore(capture, property); }

    internal void RecordArrayElementCapture(CaptureId capture, IArrayElementReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        RecordCaptureStore(capture, element);
    }

    internal IArrayElementReferenceOperation? CapturedArrayElement(IOperation operation)
    { return CapturedStore<IArrayElementReferenceOperation>(operation); }

    // A direct array element, or the element its flow capture was recorded from.
    internal IArrayElementReferenceOperation? ResolvedArrayElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation as IArrayElementReferenceOperation ?? CapturedArrayElement(operation);
    }

    // The captured store operation behind a flow capture, in field, array
    // element, then property order. Record sites assign each capture id
    // exactly one kind, so this matches the per-site resolution chains.
    internal IOperation? ResolvedCapturedStore(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CapturedField(operation) as IOperation ?? CapturedArrayElement(operation) as IOperation ?? CapturedProperty(operation);
    }

    // Heap storage exposed for a plain flow capture: recorded storage first,
    // then an implicit-this receiver, then the capture's own variable when
    // the capture is not a field, array element or property store and not an
    // initialization capture. Callers that also reject initialization
    // captures for the storage and receiver branches keep their outer gate.
    internal IrVarId? CapturedHeapStorage(IFlowCaptureReferenceOperation capture)
    {
        capture = RepositoryParameterGuard.NotNull(capture, nameof(capture));
        if (CapturedStorage(capture) is { } capturedStorage)
        { return capturedStorage; }
        if (IsThisCapture(capture.Id) && Receiver is { } receiver)
        { return receiver.Current; }
        return capture.Type != null && !capture.IsInitialization &&
            CapturedField(capture) == null && CapturedArrayElement(capture) == null && CapturedProperty(capture) == null
            ? Capture(capture.Id, capture.Type) : null;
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
    { return CapturedStore<IPropertyReferenceOperation>(operation); }

    internal void RecordRefLocalCapture(CaptureId capture, ILocalReferenceOperation local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        RecordCaptureStore(capture, local);
    }

    internal ILocalReferenceOperation? CapturedRefLocal(IOperation operation)
    { return CapturedStore<ILocalReferenceOperation>(operation); }
}
