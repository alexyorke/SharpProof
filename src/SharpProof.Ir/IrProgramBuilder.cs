namespace SharpProof.Ir;

internal sealed class IrProgramBuilder(IrFactory factory)
{
    private static long s_nextScope;
    private readonly IrFactory _factory =
        ArgumentNullGuard.NotNull(factory, nameof(factory));
    private readonly long _scope = Interlocked.Increment(ref s_nextScope);
    private readonly List<BlockDraft> _blocks = [];
    private int _nextInstruction;
    private IrBlockId? _entry;
    private IrStringId? _callBodyName;
    private IrStringId? _callContinuedName;
    private bool _built;

    internal void EnsureBlockCapacity(int additionalBlocks)
    {
        var needed = _blocks.Count + additionalBlocks;
        if (_blocks.Capacity < needed)
        {
            _blocks.Capacity = needed;
        }
    }

    public IrBlockId CreateBlock(string? name = null)
    {
        EnsureMutable();
        var id = new IrBlockId(_scope, _blocks.Count);
        var nameId = string.IsNullOrWhiteSpace(name)
            ? (IrStringId?)null
            : _factory.InternString(name!);
        _blocks.Add(new BlockDraft(id, nameId));
        _entry ??= id;
        return id;
    }

    internal IrBlockId CreateCallBodyBlock(int instructionCapacity = 4)
    {
        EnsureMutable();
        var id = new IrBlockId(_scope, _blocks.Count);
        _callBodyName ??= _factory.InternString("call:body");
        _blocks.Add(new BlockDraft(id, _callBodyName, instructionCapacity > 0 ? instructionCapacity : 4));
        _entry ??= id;
        return id;
    }

    internal IrBlockId CreateCallContinuedBlock()
    {
        EnsureMutable();
        var id = new IrBlockId(_scope, _blocks.Count);
        _callContinuedName ??= _factory.InternString("call:continued");
        _blocks.Add(new BlockDraft(id, _callContinuedName));
        _entry ??= id;
        return id;
    }

    public void SetEntry(IrBlockId entry)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        EnsureMutable();
        GetBlock(entry);
        _entry = entry;
    }

    public IrMemberLocation MemberLocation(IrMemberId member, IrTerm? receiver, params IrTerm[] arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        ArgumentNullGuard.NotNull(arguments, nameof(arguments));
        return MemberLocationSnapshot(member, receiver, [.. arguments]);
    }

    internal IrMemberLocation MemberLocationSnapshot(IrMemberId member, IrTerm? receiver, ImmutableArray<IrTerm> arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var memberInfo = _factory.GetMemberInfo(member);
        _factory.ValidateCallShape(
            memberInfo,
            receiver,
            arguments,
            nameof(arguments));
        return new IrMemberLocation(
            memberInfo.ReturnType,
            member,
            receiver,
            arguments);
    }

    public IrSequenceLocation SequenceLocation(IrTerm sequence, IrTerm index)
    {
        var elementType = _factory.ValidateSequenceTerms(
            sequence, index,
            "A sequence location requires a sequence term.",
            "A sequence location requires an integer index.",
            nameof(sequence), nameof(index));
        return new IrSequenceLocation(
            elementType, sequence, index);
    }

    public IrAllocationInstruction Allocate(IrBlockId block, OperationId operation, IrTypeId allocatedType, IrVarId? target = null,
        IrTerm? length = null, ImmutableArray<IrTerm> /* SPINT001: all values valid - default denotes no array initializers */ initialValues = default)
    { RepositoryParameterGuard.ThrowIfInvalid(allocatedType.IsDefault, nameof(allocatedType)); RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation)); return Append(block, new IrAllocationInstruction(NextInstructionId(), operation, allocatedType, target, length, initialValues)); }

    public IrWriteInstruction Write(IrBlockId block, OperationId operation, IrWriteRegion region)
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation)); return Append(block, new IrWriteInstruction(NextInstructionId(), operation, region)); }

    // An element or field write with a known owner but no modeled value.
    public IrWriteInstruction Write(IrBlockId block, OperationId operation, IrWriteRegion region, IrTerm sequence)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        sequence = RepositoryParameterGuard.NotNull(sequence, nameof(sequence));
        return Append(block, new IrWriteInstruction(NextInstructionId(), operation, region, sequence));
    }

    // Stores one cell, or every cell in [index, index + length). A range uses
    // Int32 positions and length. The caller guards nullness and the complete
    // nonnegative in-bounds interval; replay independently rejects invalid IR.
    public IrWriteInstruction ElementStore(IrBlockId block, OperationId operation, IrTerm sequence, IrTerm index, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Append(block, new IrWriteInstruction(NextInstructionId(), operation,
            ArgumentNullGuard.NotNull(sequence, nameof(sequence)), ArgumentNullGuard.NotNull(index, nameof(index)),
            ArgumentNullGuard.NotNull(value, nameof(value))));
    }

    public IrWriteInstruction ElementStore(IrBlockId block, OperationId operation, IrTerm sequence, IrTerm index, IrTerm value, IrTerm? length)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Append(block, new IrWriteInstruction(NextInstructionId(), operation,
            ArgumentNullGuard.NotNull(sequence, nameof(sequence)), ArgumentNullGuard.NotNull(index, nameof(index)),
            ArgumentNullGuard.NotNull(value, nameof(value)), length));
    }

    // Stores value in receiver's field; the caller has already guarded the
    // receiver's nullness.
    public IrWriteInstruction FieldStore(IrBlockId block, OperationId operation, IrWriteRegion region, IrTerm receiver,
        IrMemberId field, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(field.IsDefault, nameof(field));
        receiver = ArgumentNullGuard.NotNull(receiver, nameof(receiver));
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        return FieldStore(block, operation, region, receiver, field, value, null);
    }

    public IrWriteInstruction FieldStore(IrBlockId block, OperationId operation, IrWriteRegion region, IrTerm receiver,
        IrMemberId field, IrTerm value, IrTerm? key)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(field.IsDefault, nameof(field));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Append(block, new IrWriteInstruction(NextInstructionId(), operation, region,
            ArgumentNullGuard.NotNull(receiver, nameof(receiver)), field, ArgumentNullGuard.NotNull(value, nameof(value)), key));
    }

    public IrLockInstruction Lock(IrBlockId block, OperationId operation, IrTerm receiver)
    { receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver)); RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation)); return Append(block, new IrLockInstruction(NextInstructionId(), operation, receiver)); }

    public IrAssignInstruction Assign(IrBlockId block, OperationId operation, IrVarId target, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return Append(
            block,
            new IrAssignInstruction(
                NextInstructionId(), operation, target, value));
    }

    public IrLoadInstruction Load(IrBlockId block, OperationId operation, IrVarId target, IrLocation location)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        return Append(
            block,
            new IrLoadInstruction(
                NextInstructionId(), operation, target, location));
    }

    public IrStoreInstruction Store(IrBlockId block, OperationId operation, IrLocation location, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return Append(
            block,
            new IrStoreInstruction(
                NextInstructionId(), operation, location, value));
    }

    public IrCallInstruction Call(
        IrBlockId block,
        OperationId operation,
        IrVarId? target,
        IrMemberId member,
        IrTerm? receiver,
        params IrTerm[] arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        ArgumentNullGuard.NotNull(arguments, nameof(arguments));

        return Append(
            block,
            new IrCallInstruction(
                NextInstructionId(), operation, target, member, receiver,
                [.. arguments]));
    }

    // Whether any call was added: a call may run code this body does not hold.
    internal bool HasCall { get; private set; }

    // Variables that such a call may write through a reference.
    internal HashSet<IrVarId> CallWritten { get; } = [];

    internal IrCallInstruction CallSnapshot(
        IrBlockId block,
        OperationId operation,
        IrVarId? target,
        IrMemberId member,
        IrTerm? receiver,
        ImmutableArray<IrTerm> arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        HasCall = true;
        return Append(
            block,
            new IrCallInstruction(
                NextInstructionId(), operation, target, member, receiver, arguments));
    }
    public IrAssumeInstruction Assume(IrBlockId block, OperationId operation, IrTerm condition)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        condition = RepositoryParameterGuard.NotNull(condition, nameof(condition));
        return Append(
            block,
            new IrAssumeInstruction(
                NextInstructionId(), operation, condition));
    }

    public IrAssertInstruction Assert(IrBlockId block, OperationId operation, IrTerm condition)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        condition = RepositoryParameterGuard.NotNull(condition, nameof(condition));
        return Append(
            block,
            new IrAssertInstruction(
                NextInstructionId(), operation, condition));
    }

    public IrHavocInstruction Havoc(
        IrBlockId block,
        OperationId operation,
        IrHavocKind havocKind,
        params IrVarId[] variables)
    {
        variables = RepositoryParameterGuard.NotNull(variables, nameof(variables));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Havoc(block, operation, havocKind, IrHavocOrigin.Approximation, variables);
    }

    public IrHavocInstruction Havoc(
        IrBlockId block, OperationId operation, IrHavocKind havocKind,
        IrHavocOrigin origin, params IrVarId[] variables)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        ArgumentNullGuard.NotNull(variables, nameof(variables));

        return HavocSnapshot(block, operation, havocKind, origin, variables.ToImmutableArray());
    }

    internal IrHavocInstruction HavocSnapshot(
        IrBlockId block, OperationId operation, IrHavocKind havocKind,
        IrHavocOrigin origin, ImmutableArray<IrVarId> variables)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.RequireInitialized(variables.IsDefault, nameof(variables), "Array must be initialized.");
        // Most havocs name one variable, which needs no set or sort.
        var distinct = variables.Length == 0 || variables.Length == 1 && !variables[0].IsDefault ? variables : variables
            .Distinct()
            .OrderBy(static variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable.Value))
            .ToImmutableArray();
        return Append(
            block,
            new IrHavocInstruction(
                NextInstructionId(), operation, havocKind, distinct, origin));
    }

    public IrBranchInstruction Branch(
        IrBlockId block, OperationId operation, IrTerm condition,
        IrBlockId whenTrue, IrBlockId whenFalse)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(whenFalse.IsDefault, nameof(whenFalse));
        RepositoryParameterGuard.ThrowIfInvalid(whenTrue.IsDefault, nameof(whenTrue));
        condition = RepositoryParameterGuard.NotNull(condition, nameof(condition));
        return Append(
            block,
            new IrBranchInstruction(
                NextInstructionId(), operation, condition, whenTrue, whenFalse));
    }

    public IrGotoInstruction Goto(IrBlockId block, OperationId operation, IrBlockId target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        return Append(
            block,
            new IrGotoInstruction(
                NextInstructionId(), operation, target));
    }

    public IrReturnInstruction Return(IrBlockId block, OperationId operation, IrTerm? value = null)
    {
        EnsureMutable();
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Append(
            block,
            new IrReturnInstruction(
                NextInstructionId(), operation, value));
    }

    public IrThrowInstruction Throw(IrBlockId block, OperationId operation,
        IrExceptionKind exceptionKind, IrBlockId target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        return Append(block, new IrThrowInstruction(NextInstructionId(), operation, exceptionKind, target));
    }

    public IrExceptionalExitInstruction ExceptionalExit(IrBlockId block, OperationId operation)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        return Append(block, new IrExceptionalExitInstruction(NextInstructionId(), operation));
    }

    internal IrAssignInstruction CloneValidatedAssign(IrBlockId block, OperationId operation, IrVarId target, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        EnsureMutable();
        return AppendValidated(block, new IrAssignInstruction(NextInstructionId(), operation, target, value));
    }

    internal IrInstruction CloneValidatedInstruction(
        IrBlockId block,
        IrInstruction instruction,
        IrBlockId /* SPINT001: all values valid - default for non-branching instructions */ targetBlock = default,
        IrBlockId /* SPINT001: all values valid - default for non-branching instructions */ falseBlock = default,
        IrInstructionMap? copy = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        instruction = RepositoryParameterGuard.NotNull(instruction, nameof(instruction));
        EnsureMutable();
        var id = NextInstructionId();
        copy ??= IrInstructionMap.Identity;
        var site = copy.Site(instruction.Operation);
        IrInstruction cloned = instruction switch
        {
            IrAllocationInstruction allocation =>
                new IrAllocationInstruction(id, site, allocation.AllocatedType, copy.Variable(allocation.Target),
                    copy.Optional(allocation.Length), copy.Terms(allocation.InitialValues)),
            IrLockInstruction synchronization =>
                new IrLockInstruction(id, site, copy.Term(synchronization.Receiver)),
            IrWriteInstruction { Target: { } stored, Field: null, Index: { } index, Value: { } value } write =>
                new IrWriteInstruction(id, site, copy.Term(stored), copy.Term(index), copy.Term(value), copy.Optional(write.Length)),
            IrWriteInstruction { Target: { } storedReceiver, Field: { } field, Value: { } value } write =>
                new IrWriteInstruction(id, site, write.Region, copy.Term(storedReceiver), field, copy.Term(value), copy.Optional(write.Index)),
            IrWriteInstruction { Target: { } named, Value: null } write =>
                new IrWriteInstruction(id, site, write.Region, copy.Term(named)),
            IrWriteInstruction write =>
                new IrWriteInstruction(id, site, write.Region),
            IrHavocInstruction havoc =>
                new IrHavocInstruction(id, site, havoc.HavocKind, copy.Variables(havoc.Variables), havoc.Origin),
            IrCallInstruction call => CloneCall(id, call),
            IrBranchInstruction branch =>
                new IrBranchInstruction(id, site, copy.Term(branch.Condition), targetBlock, falseBlock),
            IrGotoInstruction =>
                new IrGotoInstruction(id, site, targetBlock),
            IrThrowInstruction thrown =>
                new IrThrowInstruction(id, site, thrown.ExceptionKind, targetBlock),
            IrExceptionalExitInstruction =>
                new IrExceptionalExitInstruction(id, site),
            _ => throw new ArgumentException("Instruction kind cannot be cloned directly.", nameof(instruction))
        };
        return AppendValidated(block, cloned);

        IrCallInstruction CloneCall(IrInstructionId instructionId, IrCallInstruction call)
        {
            HasCall = true;
            return new IrCallInstruction(instructionId, site, copy.Variable(call.Target), call.Member,
                copy.Optional(call.Receiver), copy.Terms(call.Arguments));
        }
    }

    public IrProgram Build()
    {
        EnsureMutable();
        if (_entry == null)
        {
            throw new InvalidOperationException(
                "A program must contain at least one block.");
        }

        var blocks = ImmutableArray.CreateBuilder<IrBasicBlock>();
        foreach (var block in _blocks)
        {
            if (block.Instructions.Count == 0 ||
                !block.Instructions[block.Instructions.Count - 1].IsTerminal)
            {
                throw new InvalidOperationException(
                    "Every program block must end in a control-flow terminator.");
            }

            blocks.Add(block.Freeze());
        }
        _built = true;
        return new IrProgram(
            _factory,
            _scope,
            _entry.Value,
            blocks.ToImmutable());
    }

    private T Append<T>(IrBlockId blockId, T instruction) where T : IrInstruction, IIrTerminator
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(instruction.Operation);
        instruction.Accept(TerminatorValidationVisitor.Instance, this);
        return AppendValidated(blockId, instruction);
    }

    private IrLockInstruction Append(IrBlockId blockId, IrLockInstruction synchronization)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(synchronization.Operation);
        if (_factory.GetTypeInfo(ValidateTerm(synchronization.Receiver, "receiver")).Kind is not
            (IrTypeKind.Reference or IrTypeKind.String or IrTypeKind.Sequence))
        { throw InvalidArgument("Synchronization requires a reference receiver.", "receiver"); }
        return AppendValidated(blockId, synchronization);
    }

    private IrWriteInstruction Append(IrBlockId blockId, IrWriteInstruction write)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(write.Operation);
        if (!Enum.IsDefined(typeof(IrWriteRegion), write.Region))
        { throw InvalidArgument("A write region is undefined.", "region"); }
        if (write.Field is { } field)
        {
            var fieldInfo = _factory.GetMemberInfo(field);
            if (write.Region is not (IrWriteRegion.Field or IrWriteRegion.Parameter) || write.Target == null ||
                write.Value == null ||
                (write.Index == null ? !fieldInfo.ParameterTypes.IsEmpty :
                    fieldInfo.ParameterTypes.Length != 1 ||
                    ValidateTerm(write.Index, "index") != fieldInfo.ParameterTypes[0] ||
                    _factory.GetTypeInfo(write.Index.Type).Kind != IrTypeKind.Integer) ||
                !IrFieldSites.IsField(_factory, field) || fieldInfo.IsStatic ||
                _factory.GetTypeInfo(ValidateTerm(write.Target, "target")).Kind != IrTypeKind.Reference ||
                ValidateTerm(write.Value, "value") != fieldInfo.ReturnType)
            { throw InvalidArgument("A field store requires an object, an instance field and a value of its type.", "field"); }
        }
        else if (write is { Target: { } named, Index: null, Value: null, Length: null })
        {
            var kind = _factory.GetTypeInfo(ValidateTerm(named, "target")).Kind;
            if (write.Region == IrWriteRegion.Field)
            {
                if (kind != IrTypeKind.Reference)
                { throw InvalidArgument("A named field write requires an object.", "target"); }
            }
            else if (write.Region != IrWriteRegion.Element || kind != IrTypeKind.Sequence)
            { throw InvalidArgument("A named element write requires an array.", "target"); }
        }
        else if (write.Target is { } stored)
        {
            var sequenceType = _factory.GetTypeInfo(ValidateTerm(stored, "target"));
            if (write.Region != IrWriteRegion.Element || sequenceType.Kind != IrTypeKind.Sequence ||
                write.Index == null || write.Value == null ||
                _factory.GetTypeInfo(ValidateTerm(write.Index, "index")).Kind != IrTypeKind.Integer ||
                write.Length is { } rangeLength && (ValidateTerm(rangeLength, "length") != _factory.IntegerType || write.Index.Type != _factory.IntegerType) ||
                ValidateTerm(write.Value, "value") != sequenceType.ElementType)
            { throw InvalidArgument("An element store requires an array, an integer index and a value of its element type.", "target"); }
        }
        return AppendValidated(blockId, write);
    }

    private IrAllocationInstruction Append(IrBlockId blockId, IrAllocationInstruction allocation)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(allocation.Operation);
        if (_factory.GetTypeInfo(allocation.AllocatedType).Kind is not (IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String))
        { throw InvalidArgument("An allocation requires a reference, sequence or string type.", "allocatedType"); }
        var stringAllocation = _factory.GetTypeInfo(allocation.AllocatedType).Kind == IrTypeKind.String && allocation.Length != null;
        if (stringAllocation && (allocation.InitialValues.Length != 1 || allocation.InitialValues[0] is not IrIntegerTerm character ||
            _factory.GetTypeInfo(ValidateTerm(character, "initialValues")) is not { Kind: IrTypeKind.Integer, Width: 16, Signed: false } ||
            character.Value < 0 || character.Value > char.MaxValue || char.IsSurrogate((char)(int)character.Value)))
        { throw InvalidArgument("A repeated string requires one constant character outside the surrogate range.", "initialValues"); }
        if (allocation.Target is { } allocatedTarget &&
            (_factory.GetTypeInfo(allocation.AllocatedType).Kind != IrTypeKind.Reference &&
                !((_factory.GetTypeInfo(allocation.AllocatedType).Kind == IrTypeKind.Sequence || stringAllocation) && allocation.Length != null) ||
                _factory.GetVariableInfo(allocatedTarget).Type != allocation.AllocatedType))
        { throw InvalidArgument("An identity-producing allocation requires matching reference storage.", "target"); }
        if (allocation.Length is { } length &&
            ((_factory.GetTypeInfo(allocation.AllocatedType).Kind != IrTypeKind.Sequence && !stringAllocation) || allocation.Target == null ||
                ValidateTerm(length, "length") != _factory.IntegerType))
        { throw InvalidArgument("An array or repeated string allocation requires Total matching storage and an Int32 length.", "length"); }
        if (!stringAllocation && !allocation.InitialValues.IsEmpty)
        {
            if (allocation.Length is not IrIntegerTerm dimension || dimension.Value != allocation.InitialValues.Length)
            { throw InvalidArgument("An initialized array requires its exact constant length.", "initialValues"); }
            var elementType = _factory.GetTypeInfo(allocation.AllocatedType).ElementType;
            foreach (var initial in allocation.InitialValues)
            {
                if (initial is not (IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrNullTerm) ||
                    ValidateTerm(initial, "initialValues") != elementType)
                { throw InvalidArgument("Array initializers require matching constant elements.", "initialValues"); }
            }
        }
        return AppendValidated(blockId, allocation);
    }

    private IrAssignInstruction Append(IrBlockId blockId, IrAssignInstruction value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(value.Operation);
        RequireSameType(
            _factory.GetVariableInfo(value.Target).Type, ValidateTerm(value.Value, "value"),
            "The assigned value does not match the target type.", "value");
        return AppendValidated(blockId, value);
    }

    private IrLoadInstruction Append(IrBlockId blockId, IrLoadInstruction value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(value.Operation);
        RequireSameType(
            _factory.GetVariableInfo(value.Target).Type, ValidateLocation(value.Location),
            "The loaded location does not match the target type.", "location");
        return AppendValidated(blockId, value);
    }

    private IrStoreInstruction Append(IrBlockId blockId, IrStoreInstruction value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(value.Operation);
        RequireSameType(
            ValidateLocation(value.Location), ValidateTerm(value.Value, "value"),
            "The stored value does not match the location type.", "value");
        return AppendValidated(blockId, value);
    }

    private IrCallInstruction Append(IrBlockId blockId, IrCallInstruction value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(value.Operation);
        var member = _factory.GetMemberInfo(value.Member);
        _factory.ValidateCallShape(
            member, value.Receiver, value.Arguments, "arguments");
        if (value.Target.HasValue &&
            _factory.GetVariableInfo(value.Target.Value).Type != member.ReturnType)
        {
            throw InvalidArgument(
                "The call result does not match the target type.", "target");
        }

        return AppendValidated(blockId, value);
    }

    private IrAssumeInstruction Append(IrBlockId blockId, IrAssumeInstruction instruction)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(instruction.Operation);
        ValidateBoolean(instruction.Condition, "condition");
        return AppendValidated(blockId, instruction);
    }

    private IrAssertInstruction Append(IrBlockId blockId, IrAssertInstruction instruction)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(instruction.Operation);
        ValidateBoolean(instruction.Condition, "condition");
        return AppendValidated(blockId, instruction);
    }

    private IrHavocInstruction Append(IrBlockId blockId, IrHavocInstruction value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        EnsureMutable();
        _factory.GetOperationInfo(value.Operation);
        _ = ArgumentNullGuard.RequireDefined(value.Origin, "origin");
        _ = ArgumentNullGuard.RequireDefined(
            value.HavocKind,
            "havocKind");

        var memoryOnly = value.HavocKind == IrHavocKind.Memory;
        if (memoryOnly != value.Variables.IsEmpty)
        {
            throw InvalidArgument(memoryOnly
                ? "Memory havoc cannot name variables."
                : "Variable havoc requires at least one variable.", "variables");
        }

        foreach (var variableId in value.Variables)
        {
            _factory.GetVariableInfo(variableId);
        }

        return AppendValidated(blockId, value);
    }

    private T AppendValidated<T>(IrBlockId blockId, T instruction) where T : IrInstruction
    {
        RepositoryParameterGuard.ThrowIfInvalid(blockId.IsDefault, nameof(blockId));
        var block = GetBlock(blockId);
        if (block.Instructions.Count != 0 &&
            block.Instructions[block.Instructions.Count - 1].IsTerminal)
        {
            throw new InvalidOperationException(
                "No instruction can follow a block terminator.");
        }

        _nextInstruction++;
        block.Instructions.Add(instruction);
        return instruction;
    }

    private IrInstructionId NextInstructionId()
    {
        EnsureMutable();
        return new IrInstructionId(_scope, _nextInstruction);
    }

    private sealed class TerminatorValidationVisitor : IIrTerminatorVisitor<IrProgramBuilder>
    {
        internal static TerminatorValidationVisitor Instance { get; } = new();

        public void Visit(IrBranchInstruction value, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            state.ValidateBoolean(value.Condition, "condition");
            state.GetBlock(value.WhenTrue);
            state.GetBlock(value.WhenFalse);
        }

        public void Visit(IrGotoInstruction value, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            value = RepositoryParameterGuard.NotNull(value, nameof(value));
            state.GetBlock(value.Target);
        }

        public void Visit(IrThrowInstruction value, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            _ = ArgumentNullGuard.RequireDefined(value.ExceptionKind, "exceptionKind");
            state.GetBlock(value.Target);
        }

        public void Visit(IrExceptionalExitInstruction instruction, IrProgramBuilder state)
        {
            instruction = RepositoryParameterGuard.NotNull(instruction, nameof(instruction));
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
        }

        public void Visit(IrReturnInstruction value, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            if (value.Value != null)
            {
                state.ValidateTerm(value.Value, "value");
            }

        }
    }

    private BlockDraft GetBlock(IrBlockId id)
    {
        if (id.Scope != _scope)
        {
            throw new ArgumentException(
                "The block identifier belongs to a different program builder.",
                nameof(id));
        }

        return _blocks[ArgumentNullGuard.RequireIndex(
            id.Value,
            _blocks.Count,
            nameof(id))];
    }

    private IrTypeId ValidateLocation(IrLocation location)
    {
        ArgumentNullGuard.NotNull(location, nameof(location));
        return location.Accept(LocationValidationVisitor.Instance, this);
    }

    private sealed class LocationValidationVisitor : IIrLocationVisitor<IrProgramBuilder, IrTypeId>
    {
        internal static LocationValidationVisitor Instance { get; } = new();

        public IrTypeId Visit(IrMemberLocation location, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            var memberInfo = state._factory.GetMemberInfo(location.Member);
            state._factory.ValidateCallShape(
                memberInfo, location.Receiver, location.Arguments, nameof(location));
            RequireSameType(
                memberInfo.ReturnType, location.Type, "The member location has an invalid type.", nameof(location));
            return location.Type;
        }

        public IrTypeId Visit(IrSequenceLocation location, IrProgramBuilder state)
        {
            state = RepositoryParameterGuard.NotNull(state, nameof(state));
            var elementType = state._factory.ValidateSequenceTerms(
                location.Sequence, location.Index,
                "The sequence location has an invalid type.",
                "The sequence location has an invalid type.",
                nameof(location), nameof(location));
            RequireSameType(
                elementType, location.Type, "The sequence location has an invalid type.", nameof(location));
            return location.Type;
        }
    }

    private void ValidateBoolean(IrTerm condition, string parameterName)
    {
        _ = IrFactory.RequireBooleanTerm(
            _factory,
            condition,
            parameterName,
            "The condition must be boolean.");
    }

    private IrTypeId ValidateTerm(IrTerm term, string parameterName)
    {
        ArgumentNullGuard.NotNull(term, parameterName);

        _factory.EnsureTerm(term, parameterName);
        return term.Type;
    }

    private static void RequireSameType(
        IrTypeId actual, IrTypeId expected, string detail, string parameterName)
    {
        if (actual != expected)
        {
            throw new ArgumentException(detail, parameterName);
        }
    }

    private static ArgumentException InvalidArgument(
        string detail, string parameterName)
    {
        return new(detail, parameterName);
    }

    private void EnsureMutable()
    {
        if (_built)
        {
            throw new InvalidOperationException(
                "The program builder has already been consumed.");
        }
    }

    private sealed class BlockDraft(IrBlockId id, IrStringId? name, int capacity = 8)
    {
        internal IrBlockId Id { get; } = (id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : id);
        internal IrStringId? Name { get; } = name;
        // Most blocks hold a few instructions, fewer than a builder's default room.
        internal ImmutableArray<IrInstruction>.Builder Instructions { get; } = ImmutableArray.CreateBuilder<IrInstruction>(capacity);

        internal IrBasicBlock Freeze()
        {
            return new(Id, Name, Instructions.Count == Instructions.Capacity
                ? Instructions.MoveToImmutable()
                : Instructions.ToImmutable());
        }
    }
}

// Rebinds operands and operation sites when a validated instruction is copied
// to another frame in the same factory. Unmapped ids stay shared.
internal sealed class IrInstructionMap
{
    internal static readonly IrInstructionMap Identity = new([], [], []);

    private readonly Dictionary<IrVarId, IrVarId> _variables;
    private readonly Dictionary<OperationId, OperationId> _operations;
    private readonly Dictionary<IrId, IrTerm> _terms;

    internal IrInstructionMap(Dictionary<IrVarId, IrVarId> variables, Dictionary<OperationId, OperationId> operations,
        Dictionary<IrId, IrTerm> terms)
    {
        _variables = RepositoryParameterGuard.NotNull(variables, nameof(variables));
        _operations = RepositoryParameterGuard.NotNull(operations, nameof(operations));
        _terms = RepositoryParameterGuard.NotNull(terms, nameof(terms));
    }

    internal IrVarId Variable(IrVarId variable /* SPINT001: all values valid - an unknown id is its own copy */)
    { return _variables.TryGetValue(variable, out var copied) ? copied : variable; }

    internal IrVarId? Variable(IrVarId? variable)
    { return variable is { } present ? Variable(present) : null; }

    internal IrTerm Term(IrTerm term)
    {
        term = RepositoryParameterGuard.NotNull(term, nameof(term));
        return _terms.TryGetValue(term.Id, out var copied) ? copied : term;
    }

    internal IrTerm? Optional(IrTerm? term)
    { return term == null ? null : Term(term); }

    internal ImmutableArray<IrTerm> Terms(ImmutableArray<IrTerm> terms)
    { return this == Identity || terms.IsDefaultOrEmpty ? terms : [.. terms.Select(Term)]; }

    internal ImmutableArray<IrVarId> Variables(ImmutableArray<IrVarId> variables /* SPINT001: all values valid - the default array names no variable */)
    { return this == Identity || variables.IsDefaultOrEmpty ? variables : [.. variables.Select(Variable)]; }

    internal OperationId Site(OperationId site /* SPINT001: all values valid - an unknown id is shared by the copy */)
    { return _operations.TryGetValue(site, out var copied) ? copied : site; }
}
