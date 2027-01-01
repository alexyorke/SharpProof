namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _referenceReturnCaptures;
    // A location may survive a branching operand. Only an update needs both
    // its location and the value read before the branch.
    private Dictionary<CaptureId, (IOperation Place, IrTerm? Original)>? _capturedStores;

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
                    if (Contains(candidates, target) && candidates.Add(source))
                    { changed = true; }
                }
            }
            foreach (var (target, source) in chains)
            {
                if (!Contains(candidates, target))
                { (nonAddress ??= []).Add(source); }
            }
        }
        foreach (var id in candidates)
        {
            if (!Contains(nonAddress, id))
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
    { return Contains(_referenceReturnCaptures, capture); }

    private GraphFacts? _graphFacts;

    internal void BindGraph(ControlFlowGraph graph)
    {
        _graphFacts = FactsOf(RepositoryParameterGuard.NotNull(graph, nameof(graph)));
    }

    internal CoreOperation Core(IOperation operation)
    {
        return TryGetStoredValue(_graphFacts?.Flow, operation, out var core) ? core : CoreOperation.Project(operation);
    }

    internal CoreKind CaptureUse(CaptureId id)
    {
        return TryGetStoredValue(_graphFacts?.Uses, id, out var role) ? role : CoreKind.Special;
    }

    internal bool IsDynamicReferenceCapture(CaptureId id)
    { return CaptureUse(id) == CoreKind.Address; }

    internal bool ReadsCapturedStore(CaptureId id)
    { return Contains(_graphFacts?.Readbacks, id); }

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
    { return CaptureUse(capture) == CoreKind.Store; }

    internal bool IsCompoundTargetCapture(CaptureId capture)
    { return CaptureUse(capture) == CoreKind.Update; }

    internal void RecordCapturedPlace(IFlowCaptureOperation capture, IrTerm? original = null)
    { (_capturedStores ??= [])[capture.Id] = (capture.Value, original); }

    internal (IOperation? Place, IrTerm? Original) CapturedPlace(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference &&
            TryGetStoredValue(_capturedStores, reference.Id, out var captured) ? captured : default;
    }

    internal IArrayElementReferenceOperation? CapturedArrayElement(IOperation operation)
    { return CapturedPlace(operation).Place as IArrayElementReferenceOperation; }

    // A direct array element, or the element its flow capture was recorded from.
    internal IArrayElementReferenceOperation? ResolvedArrayElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation as IArrayElementReferenceOperation ?? CapturedArrayElement(operation);
    }

    internal IOperation? ResolvedCapturedStore(IOperation operation)
    {
        var place = CapturedPlace(operation).Place;
        return place is IFieldReferenceOperation or IArrayElementReferenceOperation or IPropertyReferenceOperation ? place : null;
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
    { return _pinnedOperands is { Count: > 0 } && TryGetStoredValue(_pinnedOperands, operand, out var value) ? value : null; }

    internal IPropertyReferenceOperation? CapturedProperty(IOperation operation)
    { return CapturedPlace(operation).Place as IPropertyReferenceOperation; }

    internal ILocalReferenceOperation? CapturedRefLocal(IOperation operation)
    { return CapturedPlace(operation).Place as ILocalReferenceOperation; }
}
