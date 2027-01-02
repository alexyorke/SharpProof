namespace SharpProof.Ir;

internal sealed class ResourceMemoryReplay
{
    private readonly IrProgram _program;
    private readonly List<(IrInstruction Instruction, IrValue? Value)> _observed = [];
    private string? _failure;

    internal ResourceMemoryReplay(IrProgram program)
    { _program = ArgumentNullGuard.NotNull(program, nameof(program)); }

    internal void Observe(IrInstruction instruction, IrValue? value, bool approximation)
    {
        instruction = ArgumentNullGuard.NotNull(instruction, nameof(instruction));
        if (_failure != null)
        { return; }
        if (approximation)
        { _failure = "MemoryReplayApproximation"; return; }
        if (_observed.Count >= ResourceMemoryTrace.MaximumEvents / 4)
        { _failure = "MemoryReplayBudgetExceeded"; return; }
        _observed.Add((instruction, value));
    }

    internal ResourceMemoryCheck Complete(IrProgramExecutionResult execution, ResourceRuntimeLayoutContext layout,
        CancellationToken cancellation)
    {
        execution = ArgumentNullGuard.NotNull(execution, nameof(execution));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (_failure != null)
        { return Unknown(_failure); }
        if (execution.Status != IrProgramExecutionStatus.Returned || execution.ConsumedApproximation ||
            _observed.Count == 0 || _observed[_observed.Count - 1].Instruction is not IrReturnInstruction ||
            !ReferenceEquals(execution.Instruction, _observed[_observed.Count - 1].Instruction) ||
            !ReferenceEquals(execution.ReturnValue, _observed[_observed.Count - 1].Value))
        { return Unknown("MemoryReplayIncomplete"); }
        if (_program.Blocks.Length > ResourceMemoryTrace.MaximumEvents / 4)
        { return Unknown("MemoryReplayBudgetExceeded"); }
        var owned = new Dictionary<IrInstruction, (IrBasicBlock Block, int Index)>();
        foreach (var block in _program.Blocks)
        {
            cancellation.ThrowIfCancellationRequested();
            if (block.Instructions.Length > ResourceMemoryTrace.MaximumEvents - owned.Count)
            { return Unknown("MemoryReplayBudgetExceeded"); }
            for (var index = 0; index < block.Instructions.Length; index++)
            { owned.Add(block.Instructions[index], (block, index)); }
        }
        var seen = new HashSet<IrInstruction>();
        var lastUse = new Dictionary<IrVarId, int>();
        IrBasicBlock? previousBlock = null;
        var previousIndex = -1;
        for (var index = 0; index < _observed.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var instruction = _observed[index].Instruction;
            if (!owned.TryGetValue(instruction, out var location) || !seen.Add(instruction))
            { return Unknown("MemoryReplayInstructionUnowned"); }
            bool follows;
            if (previousBlock == null)
            { follows = location.Block.Id == _program.Entry && location.Index == 0; }
            else if (previousIndex + 1 < previousBlock.Instructions.Length)
            { follows = ReferenceEquals(location.Block, previousBlock) && location.Index == previousIndex + 1; }
            else
            {
                follows = location.Index == 0 && (previousBlock.Instructions[previousIndex] switch
                {
                    IrGotoInstruction next => location.Block.Id == next.Target,
                    IrBranchInstruction branch when _observed[index - 1].Value is { Kind: IrValueKind.Boolean } condition &&
                        condition.Type == _program.Factory.BooleanType => location.Block.Id == (condition.Boolean ? branch.WhenTrue : branch.WhenFalse),
                    _ => false
                });
            }
            if (!follows)
            { return Unknown("MemoryReplayTraceIncomplete"); }
            previousBlock = location.Block;
            previousIndex = location.Index;
            var reads = 0;
            foreach (var term in IrInstructionFacts.ReadTerms(instruction))
            {
                if (++reads > ResourceMemoryTrace.MaximumEvents)
                { return Unknown("MemoryReplayBudgetExceeded"); }
                if (!ResourceMemoryProgram.ReadVariables(term, _program.Factory, lastUse, index))
                { return Unknown("MemoryReplayValueUnsupported"); }
            }
        }
        var factory = _program.Factory;
        var identities = new List<IrValue>();
        var runtimeTypes = new Dictionary<int, IrTypeId>();
        var slots = new Dictionary<IrVarId, int>();
        var actualValues = new Dictionary<IrVarId, IrValue>();
        var referenceValues = new Dictionary<IrVarId, int>();
        var referenceFields = new Dictionary<(int Receiver, IrMemberId Field), int>();
        var objects = new HashSet<int>();
        var fieldSlots = new Dictionary<IrMemberId, int>();
        var pendingCaptures = new Dictionary<int, IrMemberId>();
        var frames = new HashSet<int>();
        var pendingFrameCaptures = new HashSet<(int Receiver, IrMemberId Field)>();
        var updatableFrameCaptures = new HashSet<(int Receiver, IrMemberId Field)>();
        var liveRoots = new HashSet<IrVarId>();
        var events = ImmutableArray.CreateBuilder<ResourceMemoryEvent>();
        events.Add(new(ResourceMemoryEventKind.Allocate, ResourceMemoryProgram.EmptyStringIdentity, ResourceMemoryProgram.EmptyStringIdentity, 0));
        for (var index = 0; index < _observed.Count - 1; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var (instruction, value) = _observed[index];
            switch (instruction)
            {
                case IrAllocationInstruction textAllocation when textAllocation.AllocatedType == factory.StringType:
                    if (textAllocation.Target is not { } textTarget || value is not { Kind: IrValueKind.String } ||
                        value.Type != factory.StringType || IrValue.HasUnknownStringIdentity(value) ||
                        textAllocation.Length is IrIntegerTerm textExtent && textExtent.Integer.NumericValue != value.String.Length ||
                        textAllocation.InitialValues.Length != 1 || textAllocation.InitialValues[0] is not IrIntegerTerm)
                    { return Unknown("MemoryReplayStringAllocationUnsupported"); }
                    actualValues[textTarget] = value;
                    var textFootprint = ResourceRuntimeLayout.Bound(ResourceAllocationShape.String(ResourceExpression.Literal(value.String.Length)), layout, cancellation);
                    if (textFootprint.Bounds is not { Lower.Constant: { } textLower, Upper.Constant: { } textUpper })
                    { return Unknown(textFootprint.UnknownReason ?? "MemoryReplayStringAllocationUnsupported"); }
                    if (value.String.Length == 0)
                    {
                        referenceValues[textTarget] = ResourceMemoryProgram.EmptyStringIdentity;
                        events.Add(new(ResourceMemoryEventKind.BindRoot, 0, ResourceMemoryProgram.Slot(textTarget, slots), ResourceMemoryProgram.EmptyStringIdentity));
                        liveRoots.Add(textTarget);
                        break;
                    }
                    if (Find(value, identities) != 0)
                    { return Unknown("MemoryReplayStringAllocationUnsupported"); }
                    identities.Add(value);
                    runtimeTypes[identities.Count] = factory.StringType;
                    referenceValues[textTarget] = identities.Count;
                    events.Add(new(ResourceMemoryEventKind.Allocate, identities.Count, ResourceMemoryProgram.Slot(textTarget, slots), 0, textLower, textUpper));
                    liveRoots.Add(textTarget);
                    break;
                case IrAllocationInstruction objectAllocation when objectAllocation.Length == null:
                    if (objectAllocation.Target is not { } objectTarget || value is not { Kind: IrValueKind.Reference } ||
                        objectAllocation.AllocatedType != value.Type || Find(value, identities) != 0 || !objectAllocation.InitialValues.IsEmpty)
                    { return Unknown("MemoryReplayAllocationUnsupported"); }
                    var objectFailure = ResourceMemoryProgram.TryBoundObjectAllocation(
                        factory, objectAllocation,
                        offset => index + offset < _observed.Count ? _observed[index + offset].Instruction : null,
                        identities.Count + 1, layout, "MemoryReplay", pendingCaptures, frames, pendingFrameCaptures, updatableFrameCaptures,
                        out var objectLower, out var objectUpper, cancellation);
                    if (objectFailure != null)
                    { return Unknown(objectFailure); }
                    identities.Add(value);
                    runtimeTypes[identities.Count] = objectAllocation.AllocatedType;
                    actualValues[objectTarget] = value;
                    referenceValues[objectTarget] = identities.Count;
                    objects.Add(identities.Count);
                    events.Add(new(ResourceMemoryEventKind.Allocate, identities.Count, ResourceMemoryProgram.Slot(objectTarget, slots), 0, objectLower, objectUpper));
                    liveRoots.Add(objectTarget);
                    break;
                case IrAllocationInstruction allocation:
                    if (allocation.Target is not { } target || value is not { Kind: IrValueKind.Sequence } ||
                        allocation.AllocatedType != value.Type ||
                        allocation.Length is IrIntegerTerm extent && extent.Integer.NumericValue != value.Elements.Length ||
                        !allocation.InitialValues.IsEmpty ||
                        !ResourceMemoryProgram.TryArrayStorage(factory, value.Type, out var storage) || Find(value, identities) != 0)
                    { return Unknown("MemoryReplayAllocationUnsupported"); }
                    var footprint = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(storage,
                        ResourceExpression.Literal(value.Elements.Length)), layout, cancellation);
                    if (footprint.Bounds is not { Lower.Constant: { } lower, Upper.Constant: { } upper })
                    { return Unknown(footprint.UnknownReason ?? "MemoryReplayAllocationUnsupported"); }
                    identities.Add(value);
                    runtimeTypes[identities.Count] = allocation.AllocatedType;
                    actualValues[target] = value;
                    referenceValues[target] = identities.Count;
                    events.Add(new(ResourceMemoryEventKind.Allocate, identities.Count, ResourceMemoryProgram.Slot(target, slots), 0, lower, upper));
                    liveRoots.Add(target);
                    break;
                case IrAssignInstruction assigned:
                    if (value == null || value.Type != factory.GetVariableInfo(assigned.Target).Type)
                    { return Unknown("MemoryReplayValueUnsupported"); }
                    if (!ObservedKindMatches(factory.GetTypeInfo(value.Type).Kind, value.Kind))
                    { return Unknown("MemoryReplayValueUnsupported"); }
                    if (value.Kind is IrValueKind.Sequence or IrValueKind.Reference or IrValueKind.String or IrValueKind.Null)
                    {
                        var identity = value.Kind == IrValueKind.Null ? 0 : Find(value, identities);
                        if (value.Kind != IrValueKind.Null && identity == 0)
                        { return Unknown("MemoryReplayBorrowedReference"); }
                        if (!ResourceMemoryProgram.TryReference(assigned.Value, factory, referenceValues, out var expected,
                            fields: referenceFields, ownedObjects: objects, runtimeTypes: runtimeTypes) || identity != expected)
                        { return Unknown("MemoryReplayValueUnsupported"); }
                        referenceValues[assigned.Target] = identity;
                        events.Add(new(ResourceMemoryEventKind.BindRoot, 0, ResourceMemoryProgram.Slot(assigned.Target, slots), identity));
                        liveRoots.Add(assigned.Target);
                    }
                    actualValues[assigned.Target] = value;
                    break;
                case IrWriteInstruction { IsFieldStore: true, IsStore: true, Index: null, Length: null } stored:
                    if (stored.Target == null || stored.Field is not { } field || value == null ||
                        ActualReference(stored.Target, factory, actualValues, 0) is not { } receiverValue)
                    { return Unknown("MemoryReplayFieldStoreUnsupported"); }
                    var receiver = Find(receiverValue, identities);
                    var member = factory.GetMemberInfo(field);
                    if (!objects.Contains(receiver) || member.IsStatic || !member.ParameterTypes.IsEmpty || value.Type != member.ReturnType ||
                        !ObservedKindMatches(factory.GetTypeInfo(member.ReturnType).Kind, value.Kind))
                    { return Unknown("MemoryReplayFieldStoreUnsupported"); }
                    if (!ResourceMemoryProgram.AllowCaptureFieldStore(factory, receiver, field, frames, pendingFrameCaptures, updatableFrameCaptures))
                    { return Unknown("MemoryReplayClosureCaptureUnsupported"); }
                    if (value.Kind is IrValueKind.Reference or IrValueKind.Sequence or IrValueKind.String or IrValueKind.Null)
                    {
                        var child = value.Kind == IrValueKind.Null ? 0 : Find(value, identities);
                        if (value.Kind != IrValueKind.Null && child == 0)
                        { return Unknown("MemoryReplayBorrowedReference"); }
                        if (stored.Value == null || !ResourceMemoryProgram.TryReference(stored.Value, factory, referenceValues, out var expectedChild,
                            fields: referenceFields, ownedObjects: objects, runtimeTypes: runtimeTypes) || child != expectedChild)
                        { return Unknown("MemoryReplayFieldStoreUnsupported"); }
                        if (!ResourceMemoryProgram.ValidateReferenceFieldStore(factory, receiver, field, child, frames, pendingCaptures, out var storeFailure))
                        { return Unknown("MemoryReplay" + storeFailure); }
                        referenceFields[(receiver, field)] = child;
                        events.Add(new(ResourceMemoryEventKind.StoreReference, receiver, ResourceMemoryProgram.Slot(field, fieldSlots), child));
                    }
                    break;
                case IrGotoInstruction or IrBranchInstruction or IrWriteInstruction { Region: IrWriteRegion.Local, IsStore: false }:
                    break;
                default:
                    return Unknown("MemoryReplayInstructionUnsupported");
            }
            foreach (var root in liveRoots.ToArray())
            {
                cancellation.ThrowIfCancellationRequested();
                if (!lastUse.TryGetValue(root, out var last) || last <= index)
                {
                    events.Add(new(ResourceMemoryEventKind.BindRoot, 0, slots[root], 0));
                    liveRoots.Remove(root);
                }
            }
        }
        var output = 0;
        var returned = _observed[_observed.Count - 1].Value;
        if (returned != null && returned.Kind is IrValueKind.Sequence or IrValueKind.Reference or IrValueKind.String)
        {
            output = Find(returned, identities);
            if (output == 0)
            { return Unknown("MemoryReplayBorrowedReference"); }
        }
        return ResourceMemoryTrace.Evaluate(events.ToImmutable(), output, cancellation);
    }

    private static bool ObservedKindMatches(IrTypeKind type, IrValueKind value)
    {
        return type switch
        {
            IrTypeKind.Boolean => value == IrValueKind.Boolean,
            IrTypeKind.Integer => value == IrValueKind.Integer,
            IrTypeKind.String => value is IrValueKind.String or IrValueKind.Null,
            IrTypeKind.Sequence => value is IrValueKind.Sequence or IrValueKind.Null,
            IrTypeKind.Reference => value is IrValueKind.Reference or IrValueKind.Sequence or IrValueKind.String or IrValueKind.Null,
            _ => false
        };
    }

    private static IrValue? ActualReference(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrValue> values, int depth)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        values = ArgumentNullGuard.NotNull(values, nameof(values));
        if (depth > 32)
        { return null; }
        if (term is IrVariableTerm variable)
        { return values.TryGetValue(variable.Variable, out var value) ? value : null; }
        if (term is IrCastTerm cast && (cast.Type == factory.ObjectType || cast.Type == cast.Operand.Type))
        { return ActualReference(cast.Operand, factory, values, depth + 1); }
        return null;
    }

    private static int Find(IrValue value, List<IrValue> identities)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        identities = ArgumentNullGuard.NotNull(identities, nameof(identities));
        if (value.Kind == IrValueKind.String && IrValue.HasUnknownStringIdentity(value))
        { return 0; }
        var identity = value.Kind switch { IrValueKind.Sequence => value.SequenceIdentity, IrValueKind.Reference => value.Reference, IrValueKind.String => value.String, _ => null };
        if (ReferenceEquals(identity, string.Empty))
        { return ResourceMemoryProgram.EmptyStringIdentity; }
        if (identity == null)
        { return 0; }
        for (var index = 0; index < identities.Count; index++)
        {
            var candidate = identities[index];
            var candidateIdentity = candidate.Kind switch { IrValueKind.Sequence => candidate.SequenceIdentity, IrValueKind.String => candidate.String, _ => candidate.Reference };
            if (ReferenceEquals(identity, candidateIdentity))
            { return index + 1; }
        }
        return 0;
    }

    private static ResourceMemoryCheck Unknown(string reason)
    {
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        return new(null, reason);
    }
}
