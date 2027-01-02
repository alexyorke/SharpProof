namespace SharpProof.Ir;

internal static class ResourceMemoryProgram
{
    internal const int EmptyStringIdentity = int.MaxValue;
    internal static ResourceMemoryCheck Evaluate(IrProgram program, ResourceRuntimeLayoutContext layout,
        CancellationToken cancellation)
    {
        program = ArgumentNullGuard.NotNull(program, nameof(program));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (program.Blocks.Length > ResourceMemoryTrace.MaximumEvents / 4)
        { return Unknown("MemoryProgramBudgetExceeded"); }
        if (program.Entry.Scope != program.Scope)
        { return Unknown("MalformedMemoryControlFlow"); }
        var blocks = new Dictionary<IrBlockId, IrBasicBlock>(program.Blocks.Length);
        foreach (var block in program.Blocks)
        {
            cancellation.ThrowIfCancellationRequested();
            if (block is null || block.Id.Scope != program.Scope || blocks.ContainsKey(block.Id))
            { return Unknown("MalformedMemoryControlFlow"); }
            blocks.Add(block.Id, block);
        }
        var constants = new Dictionary<IrVarId, IrTerm>();
        var references = new Dictionary<IrVarId, int>();
        var runtimeTypes = new Dictionary<int, IrTypeId>();
        var referenceFields = new Dictionary<(int Receiver, IrMemberId Field), int>();
        var scalarFields = new Dictionary<(int Receiver, IrMemberId Field), IrTerm>();
        var nextReference = 0;
        var visited = new HashSet<IrBlockId>();
        var instructions = new List<IrInstruction>();
        var current = program.Entry;
        while (visited.Add(current))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!blocks.TryGetValue(current, out var block))
            { return Unknown("MalformedMemoryControlFlow"); }
            if (block.Instructions.Length > ResourceMemoryTrace.MaximumEvents / 4 - instructions.Count)
            { return Unknown("MemoryProgramBudgetExceeded"); }
            foreach (var instruction in block.Instructions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (instruction is not (IrAssignInstruction or IrAllocationInstruction or IrBranchInstruction or
                    IrGotoInstruction or IrReturnInstruction or IrWriteInstruction { Region: IrWriteRegion.Local, IsStore: false } or
                    IrWriteInstruction { IsFieldStore: true, IsStore: true, Index: null, Length: null }))
                { return Unknown("MemoryInstructionUnsupported"); }
                UpdateReferences(instruction, program.Factory, references, referenceFields, constants, scalarFields, runtimeTypes, ref nextReference);
                UpdateConstants(instruction, constants, program.Factory, references, referenceFields, scalarFields, runtimeTypes);
            }
            instructions.AddRange(block.Instructions);
            if (block.Instructions[block.Instructions.Length - 1] is IrReturnInstruction)
            { return Extract(program.Factory, instructions, layout, cancellation); }
            if (block.Instructions[block.Instructions.Length - 1] is IrGotoInstruction next)
            { current = next.Target; }
            else if (block.Instructions[block.Instructions.Length - 1] is IrBranchInstruction branch && TryConstantCondition(branch.Condition, constants, program.Factory, references, referenceFields, scalarFields, out var taken, runtimeTypes: runtimeTypes))
            { current = taken ? branch.WhenTrue : branch.WhenFalse; }
            else
            { return Unknown("MemoryControlFlowUnsupported"); }
        }
        return Unknown("MemoryControlFlowUnsupported");
    }

    private static ResourceMemoryCheck Extract(IrFactory factory, List<IrInstruction> instructions,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        instructions = ArgumentNullGuard.NotNull(instructions, nameof(instructions));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        var unreadCopies = new HashSet<int>();
        var liveCopies = new HashSet<IrVarId>();
        var lastUse = new Dictionary<IrVarId, int>();
        for (var index = instructions.Count - 1; index >= 0; index--)
        {
            cancellation.ThrowIfCancellationRequested();
            var unreadCopy = instructions[index] is IrAssignInstruction { Value: IrVariableTerm } copy &&
                !liveCopies.Remove(copy.Target);
            if (unreadCopy)
            { unreadCopies.Add(index); }
            var readCount = 0;
            foreach (var term in IrInstructionFacts.ReadTerms(instructions[index]))
            {
                cancellation.ThrowIfCancellationRequested();
                if (++readCount > ResourceMemoryTrace.MaximumEvents)
                { return Unknown("MemoryProgramBudgetExceeded"); }
                if (!ReadVariables(term, factory, lastUse, index, 0, liveCopies, !unreadCopy))
                { return Unknown("MemoryScalarEffectUnsupported"); }
            }
        }
        var constants = new Dictionary<IrVarId, IrTerm>();
        var slots = new Dictionary<IrVarId, int>();
        var values = new Dictionary<IrVarId, int>();
        var runtimeTypes = new Dictionary<int, IrTypeId>();
        var referenceFields = new Dictionary<(int Receiver, IrMemberId Field), int>();
        var scalarFields = new Dictionary<(int Receiver, IrMemberId Field), IrTerm>();
        var trace = ImmutableArray.CreateBuilder<ResourceMemoryEvent>();
        trace.Add(new(ResourceMemoryEventKind.Allocate, EmptyStringIdentity, EmptyStringIdentity, 0));
        var nextObject = 0;
        var objects = new HashSet<int>();
        var fieldSlots = new Dictionary<IrMemberId, int>();
        var pendingCaptures = new Dictionary<int, IrMemberId>();
        var frames = new HashSet<int>();
        var pendingFrameCaptures = new HashSet<(int Receiver, IrMemberId Field)>();
        var updatableFrameCaptures = new HashSet<(int Receiver, IrMemberId Field)>();
        for (var index = 0; index < instructions.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var instruction = instructions[index];
            UpdateConstants(instruction, constants, factory, values, referenceFields, scalarFields, runtimeTypes);
            switch (instruction)
            {
                case IrAllocationInstruction textAllocation when textAllocation.AllocatedType == factory.StringType:
                    if (textAllocation.Target is not { } textTarget ||
                        ResolveValue(textAllocation.Length, constants, factory, values, referenceFields, scalarFields, runtimeTypes) is not IrIntegerTerm textLength ||
                        textLength.Integer.NumericValue < 0 || textLength.Integer.NumericValue > int.MaxValue || textAllocation.InitialValues.Length != 1 ||
                        textAllocation.InitialValues[0] is not IrIntegerTerm)
                    { return Unknown("MemoryStringAllocationUnsupported"); }
                    var textSlot = Slot(textTarget, slots);
                    var textFootprint = ResourceRuntimeLayout.Bound(ResourceAllocationShape.String(ResourceExpression.Literal(textLength.Integer.NumericValue)), layout, cancellation);
                    if (textFootprint.Bounds is not { Lower.Constant: { } textLower, Upper.Constant: { } textUpper })
                    { return Unknown(textFootprint.UnknownReason ?? "MemoryStringAllocationUnsupported"); }
                    if (textLength.Integer.NumericValue == 0)
                    {
                        values[textTarget] = EmptyStringIdentity;
                        trace.Add(new(ResourceMemoryEventKind.BindRoot, 0, textSlot, EmptyStringIdentity));
                        break;
                    }
                    values[textTarget] = ++nextObject;
                    runtimeTypes[nextObject] = factory.StringType;
                    trace.Add(new(ResourceMemoryEventKind.Allocate, nextObject, textSlot, 0, textLower, textUpper));
                    break;
                case IrAllocationInstruction objectAllocation when objectAllocation.Length == null:
                    if (objectAllocation.Target is not { } objectTarget || !objectAllocation.InitialValues.IsEmpty)
                    { return Unknown("MemoryAllocationUnsupported"); }
                    var objectFailure = TryBoundObjectAllocation(
                        factory, objectAllocation,
                        offset => index + offset < instructions.Count ? instructions[index + offset] : null,
                        nextObject + 1, layout, "Memory", pendingCaptures, frames, pendingFrameCaptures, updatableFrameCaptures,
                        out var objectLower, out var objectUpper, cancellation);
                    if (objectFailure != null)
                    { return Unknown(objectFailure); }
                    values[objectTarget] = ++nextObject;
                    runtimeTypes[nextObject] = objectAllocation.AllocatedType;
                    objects.Add(nextObject);
                    trace.Add(new(ResourceMemoryEventKind.Allocate, nextObject, Slot(objectTarget, slots), 0, objectLower, objectUpper));
                    break;
                case IrAllocationInstruction allocation:
                    if (allocation.Target is not { } target || ResolveValue(allocation.Length, constants, factory, values, referenceFields, scalarFields, runtimeTypes) is not IrIntegerTerm length || length.Integer.NumericValue < 0 ||
                        !allocation.InitialValues.IsEmpty || !TryArrayStorage(factory, allocation.AllocatedType, out var storage) ||
                        length.Integer.NumericValue > int.MaxValue)
                    { return Unknown("MemoryAllocationUnsupported"); }
                    var footprint = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(storage, ResourceExpression.Literal(length.Integer.NumericValue)), layout, cancellation);
                    if (footprint.Bounds is not { Lower.Constant: { } lower, Upper.Constant: { } upper })
                    { return Unknown(footprint.UnknownReason ?? "MemoryAllocationUnsupported"); }
                    values[target] = ++nextObject;
                    runtimeTypes[nextObject] = allocation.AllocatedType;
                    trace.Add(new(ResourceMemoryEventKind.Allocate, nextObject, Slot(target, slots), 0, lower, upper));
                    break;
                case IrAssignInstruction { Value: IrVariableTerm } deadCopy when unreadCopies.Contains(index) &&
                    !values.ContainsKey(deadCopy.Target) &&
                    !TryReference(deadCopy.Value, factory, values, out _, fields: referenceFields, runtimeTypes: runtimeTypes):
                    break;
                case IrAssignInstruction assignment:
                    if (factory.GetTypeInfo(assignment.Value.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
                    {
                        if (!TryReference(assignment.Value, factory, values, out var identity, fields: referenceFields, runtimeTypes: runtimeTypes))
                        { return Unknown("UnownedMemoryReference"); }
                        values[assignment.Target] = identity;
                        trace.Add(new(ResourceMemoryEventKind.BindRoot, 0, Slot(assignment.Target, slots), identity));
                    }
                    else if (assignment.Value is not (IrIntegerTerm or IrBooleanTerm or IrVariableTerm) &&
                        !(constants.TryGetValue(assignment.Target, out var knownCondition) && knownCondition is IrBooleanTerm or IrIntegerTerm))
                    { return Unknown("MemoryScalarEffectUnsupported"); }
                    break;
                case IrWriteInstruction { IsFieldStore: true, IsStore: true, Index: null, Length: null } stored:
                    if (stored.Target == null || stored.Value == null || stored.Field is not { } field ||
                        !TryReference(stored.Target, factory, values, out var receiver, fields: referenceFields, runtimeTypes: runtimeTypes) || receiver == 0 || !objects.Contains(receiver))
                    { return Unknown("MemoryFieldStoreUnsupported"); }
                    var member = factory.GetMemberInfo(field);
                    if (member.IsStatic || !member.ParameterTypes.IsEmpty)
                    { return Unknown("MemoryFieldStoreUnsupported"); }
                    if (!AllowCaptureFieldStore(factory, receiver, field, frames, pendingFrameCaptures, updatableFrameCaptures))
                    { return Unknown("MemoryClosureCaptureUnsupported"); }
                    if (factory.GetTypeInfo(member.ReturnType).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
                    {
                        if (!TryReference(stored.Value, factory, values, out var child, fields: referenceFields, runtimeTypes: runtimeTypes))
                        { return Unknown("MemoryFieldStoreUnsupported"); }
                        if (!ValidateReferenceFieldStore(factory, receiver, field, child, frames, pendingCaptures, out var storeFailure))
                        { return Unknown("Memory" + storeFailure); }
                        referenceFields[(receiver, field)] = child;
                        trace.Add(new(ResourceMemoryEventKind.StoreReference, receiver, Slot(field, fieldSlots), child));
                    }
                    else
                    {
                        var scalar = ResolveValue(stored.Value, constants, factory, values, referenceFields, scalarFields, runtimeTypes);
                        if (scalar is IrIntegerTerm or IrBooleanTerm)
                        { scalarFields[(receiver, field)] = scalar; }
                        else
                        {
                            scalarFields.Remove((receiver, field));
                            if (stored.Value is not IrVariableTerm)
                            { return Unknown("MemoryFieldStoreUnsupported"); }
                        }
                    }
                    break;
                case IrWriteInstruction { Region: IrWriteRegion.Local, IsStore: false }:
                case IrBranchInstruction:
                case IrGotoInstruction:
                    break;
                case IrReturnInstruction returned:
                    var output = 0;
                    if (returned.Value != null && factory.GetTypeInfo(returned.Value.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
                    {
                        if (!TryReference(returned.Value, factory, values, out output, fields: referenceFields, runtimeTypes: runtimeTypes))
                        { return Unknown("UnownedMemoryOutput"); }
                    }
                    else if (returned.Value is not (null or IrIntegerTerm or IrBooleanTerm or IrVariableTerm) &&
                        ResolveValue(returned.Value, constants, factory, values, referenceFields, scalarFields, runtimeTypes) is not (IrIntegerTerm or IrBooleanTerm))
                    { return Unknown("MemoryScalarEffectUnsupported"); }
                    return ResourceMemoryTrace.Evaluate(trace.ToImmutable(), output, cancellation);
                default:
                    return Unknown("MemoryInstructionUnsupported");
            }
            foreach (var variable in values.Keys.ToArray())
            {
                cancellation.ThrowIfCancellationRequested();
                if (!lastUse.TryGetValue(variable, out var last) || last <= index)
                {
                    trace.Add(new(ResourceMemoryEventKind.BindRoot, 0, slots[variable], 0));
                    values.Remove(variable);
                }
            }
            if (trace.Count > ResourceMemoryTrace.MaximumEvents)
            { return Unknown("MemoryProgramBudgetExceeded"); }
        }
        return Unknown("MemoryControlFlowUnsupported");
    }

    internal static int Slot<TKey>(TKey key, Dictionary<TKey, int> slots) where TKey : notnull
    {
        slots = ArgumentNullGuard.NotNull(slots, nameof(slots));
        if (!slots.TryGetValue(key, out var slot))
        { slot = slots.Count; slots.Add(key, slot); }
        return slot;
    }

    internal static bool TryArrayStorage(IrFactory factory, IrTypeId arrayType, out ResourceStorageKind storage)
    {
        storage = ResourceStorageKind.Unspecified;
        if (factory.GetTypeInfo(arrayType).ElementType is not { } element)
        { return false; }
        var type = factory.GetTypeInfo(element);
        storage = type.Kind == IrTypeKind.Boolean ? ResourceStorageKind.Byte : type.Kind == IrTypeKind.Integer ? type.Width switch
        {
            8 => ResourceStorageKind.Byte,
            16 => ResourceStorageKind.Word16,
            32 => ResourceStorageKind.Word32,
            64 => ResourceStorageKind.Word64,
            _ => ResourceStorageKind.Unspecified
        } : ResourceStorageKind.Unspecified;
        return storage != ResourceStorageKind.Unspecified;
    }

    internal static string? TryBoundObjectAllocation(IrFactory factory, IrAllocationInstruction allocation,
        Func<int, IrInstruction?> nextInstruction, int identity, ResourceRuntimeLayoutContext layout, string errorPrefix,
        Dictionary<int, IrMemberId> pendingCaptures, HashSet<int> frames,
        HashSet<(int Receiver, IrMemberId Field)> pendingFrameCaptures, HashSet<(int Receiver, IrMemberId Field)> updatableFrameCaptures,
        out System.Numerics.BigInteger lower, out System.Numerics.BigInteger upper, CancellationToken cancellation)
    {
        lower = default;
        upper = default;
        ResourceAllocationShape shape;
        IrMemberId? capturedField = null;
        var frameCaptures = ImmutableArray<IrMemberId>.Empty;
        if (factory.TryGetClosureFrameType(allocation.AllocatedType, out var frameStorage))
        {
            if (!IrClosureFrameSite.Matches(factory, allocation))
            { return errorPrefix + "ClosureCaptureIncomplete"; }
            var captures = ImmutableArray.CreateBuilder<IrMemberId>();
            for (var frameSlot = 0; frameSlot < frameStorage.Length; frameSlot++)
            {
                if (!IrClosureFrameSite.TryGetCapture(factory, allocation, nextInstruction(frameSlot + 1),
                    frameSlot, frameStorage[frameSlot], out var capture))
                { return errorPrefix + "ClosureCaptureIncomplete"; }
                captures.Add(capture);
            }
            frameCaptures = captures.ToImmutable();
            shape = ResourceAllocationShape.Object(frameStorage);
        }
        else if (IrStaticDelegateAllocationSite.Matches(factory, allocation))
        { shape = ResourceAllocationShape.Delegate(); }
        else if (IrDelegateCaptureSite.Matches(factory, allocation))
        {
            if (!IrDelegateCaptureSite.TryGetCapture(factory, allocation, nextInstruction(1), out var capture))
            { return errorPrefix + "DelegateCaptureIncomplete"; }
            shape = ResourceAllocationShape.Delegate();
            capturedField = capture;
        }
        else if (allocation.AllocatedType == factory.ObjectType)
        { shape = ResourceAllocationShape.Object([]); }
        else if (factory.TryGetObjectStorageType(allocation.AllocatedType, out var fields))
        { shape = ResourceAllocationShape.Object(fields); }
        else
        { return errorPrefix + "ObjectStorageUnavailable"; }
        var footprint = ResourceRuntimeLayout.Bound(shape, layout, cancellation);
        if (footprint.Bounds is not { Lower.Constant: { } lowerBytes, Upper.Constant: { } upperBytes })
        { return footprint.UnknownReason ?? (errorPrefix + "AllocationUnsupported"); }
        if (capturedField is { } requiredCapture)
        { pendingCaptures.Add(identity, requiredCapture); }
        if (!frameCaptures.IsEmpty)
        {
            frames.Add(identity);
            var updatable = IrClosureFrameSite.AllowsCaptureUpdates(factory, allocation);
            foreach (var capture in frameCaptures)
            {
                pendingFrameCaptures.Add((identity, capture));
                if (updatable)
                { updatableFrameCaptures.Add((identity, capture)); }
            }
        }
        lower = lowerBytes;
        upper = upperBytes;
        return null;
    }

    internal static bool AllowCaptureFieldStore(IrFactory factory, int receiver, IrMemberId field,
        HashSet<int> frames, HashSet<(int Receiver, IrMemberId Field)> pendingFrameCaptures,
        HashSet<(int Receiver, IrMemberId Field)> updatableFrameCaptures)
    {
        return (!frames.Contains(receiver) && !IrClosureFrameSite.IsCaptureField(factory, field)) ||
            pendingFrameCaptures.Remove((receiver, field)) || updatableFrameCaptures.Contains((receiver, field));
    }

    internal static bool ValidateReferenceFieldStore(IrFactory factory, int receiver, IrMemberId field, int child,
        HashSet<int> frames, Dictionary<int, IrMemberId> pendingCaptures, out string? failureSuffix)
    {
        failureSuffix = null;
        if (frames.Contains(receiver) && child == receiver)
        { failureSuffix = "ClosureCaptureUnsupported"; return false; }
        if (IrDelegateCaptureSite.IsTargetField(factory, field))
        {
            if (child == 0 || child == receiver || !pendingCaptures.TryGetValue(receiver, out var required) || required != field)
            { failureSuffix = "DelegateCaptureUnsupported"; return false; }
            pendingCaptures.Remove(receiver);
        }
        return true;
    }

    internal static bool ReadVariables(IrTerm term, IrFactory factory, Dictionary<IrVarId, int> lastUse,
        int index, int depth = 0, HashSet<IrVarId>? liveCopies = null, bool observeCopies = false)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        lastUse = ArgumentNullGuard.NotNull(lastUse, nameof(lastUse));
        if (depth > 32)
        { return false; }
        if (term is IrVariableTerm variable)
        {
            if (liveCopies == null || !lastUse.ContainsKey(variable.Variable))
            { lastUse[variable.Variable] = index; }
            if (observeCopies)
            { liveCopies!.Add(variable.Variable); }
            return true;
        }
        if (term is IrCastTerm cast)
        { return ReadVariables(cast.Operand, factory, lastUse, index, depth + 1, liveCopies, observeCopies); }
        if (term is IrUnaryTerm unary)
        { return ReadVariables(unary.Operand, factory, lastUse, index, depth + 1, liveCopies, observeCopies); }
        if (term is IrBinaryTerm binary)
        { return ReadVariables(binary.Left, factory, lastUse, index, depth + 1, liveCopies, observeCopies) && ReadVariables(binary.Right, factory, lastUse, index, depth + 1, liveCopies, observeCopies); }
        if (term is IrOpaqueTerm { Receiver: { } owner, Arguments.IsEmpty: true } && IrFieldSites.IsFieldRead(factory, term))
        { return ReadVariables(owner, factory, lastUse, index, depth + 1, liveCopies, observeCopies); }
        if (term is IrStringTerm text && factory.GetString(text.Value).Length == 0)
        { return true; }
        return term is IrIntegerTerm or IrBooleanTerm or IrNullTerm;
    }

    private static void UpdateReferences(IrInstruction instruction, IrFactory factory, Dictionary<IrVarId, int> references,
        Dictionary<(int Receiver, IrMemberId Field), int> fields, Dictionary<IrVarId, IrTerm> constants,
        Dictionary<(int Receiver, IrMemberId Field), IrTerm> scalarFields, Dictionary<int, IrTypeId> runtimeTypes, ref int next)
    {
        instruction = ArgumentNullGuard.NotNull(instruction, nameof(instruction));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        references = ArgumentNullGuard.NotNull(references, nameof(references));
        fields = ArgumentNullGuard.NotNull(fields, nameof(fields));
        constants = ArgumentNullGuard.NotNull(constants, nameof(constants));
        scalarFields = ArgumentNullGuard.NotNull(scalarFields, nameof(scalarFields));
        if (instruction is IrWriteInstruction { IsFieldStore: true, Field: { } field, Target: { } owner, Value: { } child } &&
            TryReference(owner, factory, references, out var receiver, fields: fields, runtimeTypes: runtimeTypes))
        {
            var scalar = ResolveValue(child, constants, factory, references, fields, scalarFields, runtimeTypes);
            if (scalar is IrIntegerTerm or IrBooleanTerm)
            { scalarFields[(receiver, field)] = scalar; }
            else
            { scalarFields.Remove((receiver, field)); }
            if (TryReference(child, factory, references, out var stored, fields: fields, runtimeTypes: runtimeTypes))
            { fields[(receiver, field)] = stored; }
            else
            { fields.Remove((receiver, field)); }
        }
        var identity = 0;
        var known = instruction is IrAssignInstruction assignment && TryReference(assignment.Value, factory, references, out identity, fields: fields, runtimeTypes: runtimeTypes);
        foreach (var variable in IrInstructionFacts.WrittenVariables(instruction))
        { references.Remove(variable); }
        if (known && instruction is IrAssignInstruction assigned)
        { references[assigned.Target] = identity; }
        if (instruction is IrAllocationInstruction { Target: { } target } allocation)
        {
            var allocated = allocation.AllocatedType == factory.StringType && ResolveValue(allocation.Length, constants, factory, references, fields, scalarFields, runtimeTypes) is IrIntegerTerm extent && extent.Integer.NumericValue == 0
                ? EmptyStringIdentity : ++next;
            references[target] = allocated;
            runtimeTypes[allocated] = allocation.AllocatedType;
        }
    }

    private static IrTerm? ResolveConstant(IrTerm? term, Dictionary<IrVarId, IrTerm> constants)
    {
        constants = ArgumentNullGuard.NotNull(constants, nameof(constants));
        return term is IrVariableTerm variable && constants.TryGetValue(variable.Variable, out var value) ? value : term;
    }

    private static IrTerm? ResolveValue(IrTerm? term, Dictionary<IrVarId, IrTerm> constants, IrFactory factory,
        Dictionary<IrVarId, int> references, Dictionary<(int Receiver, IrMemberId Field), int> fields,
        Dictionary<(int Receiver, IrMemberId Field), IrTerm> scalarFields, Dictionary<int, IrTypeId>? runtimeTypes, int depth = 0)
    {
        constants = ArgumentNullGuard.NotNull(constants, nameof(constants));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        references = ArgumentNullGuard.NotNull(references, nameof(references));
        fields = ArgumentNullGuard.NotNull(fields, nameof(fields));
        scalarFields = ArgumentNullGuard.NotNull(scalarFields, nameof(scalarFields));
        if (depth > 32)
        { return term; }
        term = ResolveConstant(term, constants);
        if (term is IrCastTerm cast && factory.GetTypeInfo(cast.Type) is { Kind: IrTypeKind.Integer } target &&
            ResolveValue(cast.Operand, constants, factory, references, fields, scalarFields, runtimeTypes, depth + 1) is IrIntegerTerm integer)
        {
            var number = integer.Integer.NumericValue;
            var minimum = target.Signed ? -(System.Numerics.BigInteger.One << (target.Width - 1)) : System.Numerics.BigInteger.Zero;
            var maximum = (System.Numerics.BigInteger.One << (target.Width - (target.Signed ? 1 : 0))) - 1;
            if (number >= minimum && number <= maximum)
            { return target.Signed ? factory.Integer(cast.Type, (long)number) : factory.Integer(cast.Type, (ulong)number); }
        }
        if (term is IrOpaqueTerm { Receiver: { } owner, Arguments.IsEmpty: true } read && IrFieldSites.IsFieldRead(factory, read) &&
            TryReference(owner, factory, references, out var receiver, fields: fields, runtimeTypes: runtimeTypes) && receiver != 0 &&
            scalarFields.TryGetValue((receiver, read.Member), out var literal))
        { return literal; }
        if (term is IrUnaryTerm unary)
        {
            var operand = ResolveValue(unary.Operand, constants, factory, references, fields, scalarFields, runtimeTypes, depth + 1);
            return (unary.Operator, operand) switch
            {
                (IrUnaryOperator.Not, IrBooleanTerm flag) => factory.Boolean(!flag.Value),
                (IrUnaryOperator.Negate, IrIntegerTerm number) =>
                    factory.IntegerBits(number.Type, unchecked(0UL - number.Integer.Bits) & IrInteger.Mask(number.Integer.Width)),
                _ => term
            };
        }
        if (term is not IrBinaryTerm binary)
        { return term; }
        var isEqual = binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual;
        var equal = binary.Operator == IrBinaryOperator.Equal;
        if (isEqual &&
            (binary.Left.Type != factory.StringType && binary.Right.Type != factory.StringType ||
             ResolveConstant(binary.Left, constants) is IrNullTerm || ResolveConstant(binary.Right, constants) is IrNullTerm) &&
            TryReference(ResolveConstant(binary.Left, constants)!, factory, references, out var leftRef, fields: fields, runtimeTypes: runtimeTypes) &&
            TryReference(ResolveConstant(binary.Right, constants)!, factory, references, out var rightRef, fields: fields, runtimeTypes: runtimeTypes))
        { return factory.Boolean(equal == (leftRef == rightRef)); }
        var left = ResolveValue(binary.Left, constants, factory, references, fields, scalarFields, runtimeTypes, depth + 1);
        if (binary.Operator is IrBinaryOperator.AndAlso or IrBinaryOperator.OrElse && left is IrBooleanTerm guard)
        { return guard.Value == (binary.Operator == IrBinaryOperator.OrElse) ? guard : ResolveValue(binary.Right, constants, factory, references, fields, scalarFields, runtimeTypes, depth + 1); }
        var right = ResolveValue(binary.Right, constants, factory, references, fields, scalarFields, runtimeTypes, depth + 1);
        if (isEqual && left is IrBooleanTerm leftFlag && right is IrBooleanTerm rightFlag)
        { return factory.Boolean(equal == (leftFlag.Value == rightFlag.Value)); }
        if (left is not IrIntegerTerm leftNumber || right is not IrIntegerTerm rightNumber || leftNumber.Type != rightNumber.Type)
        { return term; }
        if (isEqual)
        { return factory.Boolean(equal == (leftNumber.Integer.Bits == rightNumber.Integer.Bits)); }
        if (binary.Operator is IrBinaryOperator.Divide or IrBinaryOperator.Remainder && rightNumber.Integer.Bits == 0)
        { return term; }
        var evaluated = IrBitVectorOperations.Evaluate(binary.Operator, leftNumber.Integer, rightNumber.Integer);
        return evaluated.Kind switch
        {
            IrScalarResultKind.Integer => factory.IntegerBits(leftNumber.Type, evaluated.Bits),
            IrScalarResultKind.Boolean => factory.Boolean(evaluated.Bits != 0),
            _ => term
        };
    }

    private static void UpdateConstants(IrInstruction instruction, Dictionary<IrVarId, IrTerm> constants,
        IrFactory factory, Dictionary<IrVarId, int> references, Dictionary<(int Receiver, IrMemberId Field), int> fields,
        Dictionary<(int Receiver, IrMemberId Field), IrTerm> scalarFields, Dictionary<int, IrTypeId> runtimeTypes)
    {
        instruction = ArgumentNullGuard.NotNull(instruction, nameof(instruction));
        constants = ArgumentNullGuard.NotNull(constants, nameof(constants));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        references = ArgumentNullGuard.NotNull(references, nameof(references));
        fields = ArgumentNullGuard.NotNull(fields, nameof(fields));
        scalarFields = ArgumentNullGuard.NotNull(scalarFields, nameof(scalarFields));
        var value = instruction is IrAssignInstruction assignment ? ResolveValue(assignment.Value, constants, factory, references, fields, scalarFields, runtimeTypes) : null;
        foreach (var variable in IrInstructionFacts.WrittenVariables(instruction))
        { constants.Remove(variable); }
        if (instruction is IrAssignInstruction assigned && value is IrIntegerTerm or IrBooleanTerm or IrNullTerm)
        { constants[assigned.Target] = value; }
    }

    private static bool TryConstantCondition(IrTerm condition, Dictionary<IrVarId, IrTerm> constants,
        IrFactory factory, Dictionary<IrVarId, int> references, Dictionary<(int Receiver, IrMemberId Field), int> fields,
        Dictionary<(int Receiver, IrMemberId Field), IrTerm> scalarFields, out bool value, int depth = 0,
        Dictionary<int, IrTypeId>? runtimeTypes = null)
    {
        if (ResolveValue(condition, constants, factory, references, fields, scalarFields, runtimeTypes, depth) is IrBooleanTerm literal)
        { value = literal.Value; return true; }
        value = false;
        return false;
    }

    internal static bool TryReference(IrTerm term, IrFactory factory, Dictionary<IrVarId, int> values, out int identity, int depth = 0,
        Dictionary<(int Receiver, IrMemberId Field), int>? fields = null, HashSet<int>? ownedObjects = null,
        Dictionary<int, IrTypeId>? runtimeTypes = null)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        values = ArgumentNullGuard.NotNull(values, nameof(values));
        identity = 0;
        if (depth > 32)
        { return false; }
        if (term is IrCastTerm cast &&
            factory.GetTypeInfo(cast.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String &&
            factory.GetTypeInfo(cast.Operand.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
        {
            if (!TryReference(cast.Operand, factory, values, out identity, depth + 1, fields, ownedObjects, runtimeTypes))
            { return false; }
            if (identity == 0 || IsReferenceCastAdmitted(factory, cast.Operand.Type, cast.Type))
            { return true; }
            var actual = identity == EmptyStringIdentity ? factory.StringType
                : runtimeTypes != null && runtimeTypes.TryGetValue(identity, out var recorded) ? recorded : default;
            return !actual.IsDefault && IsReferenceCastAdmitted(factory, actual, cast.Type);
        }
        if (term is IrStringTerm text && factory.GetString(text.Value).Length == 0)
        { identity = EmptyStringIdentity; return true; }
        if (fields != null && term is IrOpaqueTerm { Receiver: { } owner, Arguments.IsEmpty: true } read &&
            IrFieldSites.IsFieldRead(factory, term) &&
            TryReference(owner, factory, values, out var receiver, depth + 1, fields, ownedObjects, runtimeTypes) && receiver != 0)
        {
            if (fields.TryGetValue((receiver, read.Member), out identity))
            { return true; }
            var member = factory.GetMemberInfo(read.Member);
            return ownedObjects != null && ownedObjects.Contains(receiver) && !member.IsStatic && member.ParameterTypes.IsEmpty;
        }
        return term is IrNullTerm || term is IrVariableTerm variable && values.TryGetValue(variable.Variable, out identity);
    }

    private static bool IsReferenceCastAdmitted(IrFactory factory, IrTypeId source, IrTypeId target)
    {
        if (source == target || target == factory.ObjectType || factory.GetImplementedReferenceInterfaces(source).Contains(target) ||
            factory.TryGetRuntimeConversion(source, target, out var converts) && converts)
        { return true; }
        var current = source;
        for (var depth = 0; depth < 32 && factory.TryGetClosedClassReferenceBase(current, out var parent) && parent is { } next; depth++)
        {
            if (next == target || factory.GetImplementedReferenceInterfaces(next).Contains(target))
            { return true; }
            current = next;
        }
        return false;
    }

    private static ResourceMemoryCheck Unknown(string reason)
    {
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        return new(null, reason);
    }
}
