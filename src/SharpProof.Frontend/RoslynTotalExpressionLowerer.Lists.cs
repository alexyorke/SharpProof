namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private readonly ImmutableDictionary<(string Name, IrTypeId Value), IrMemberId>.Builder _listFields = ImmutableDictionary.CreateBuilder<(string Name, IrTypeId Value), IrMemberId>();

    private IrMemberId ListField(string name, IrTypeId value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(value.IsDefault, nameof(value));
        var storage = (Name: name, Value: value);
        if (_listFields.TryGetValue(storage, out var field))
        { return field; }
        var identity = _factory.InternExternalIdentity(("list", name, value), EqualityComparer<(string, string, IrTypeId)>.Default);
        field = _factory.GetOrCreateMemberSnapshot(identity, _factory.ObjectType, IrFieldSites.Prefix + "list:" + name, value,
            false, name == "count" ? [] : [_factory.IntegerType]);
        _listFields.AddUnique(storage, field);
        return field;
    }

    private IrTerm ListCount(IrTerm owner)
    {
        return _factory.Binary(IrBinaryOperator.BitwiseAnd,
            _factory.PureOpaque(ListField("count", _factory.IntegerType), owner), _factory.Integer(int.MaxValue));
    }

    private GuardedExpression? ListClause(IPropertyReferenceOperation property, TotalParameterState state, int depth)
    {
        if (property.Instance is not { } instance || property.Property.GetMethod is not { } getter)
        { return null; }
        var knownElement = _context.KnownValueType(getter.ContainingType.TypeArguments.FirstOrDefault());
        if (!CSharpOperationSemantics.IsListStateMember(getter, knownElement) ||
            !CSharpOperationSemantics.IsConcreteListStateMember(getter, knownElement) && !_context.IsExactList(instance))
        { return null; }
        var receiver = LowerClause(instance, state, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Failed(property, receiver.Classification.Abstention); }
        var owner = AsObject(receiver.Value);
        var safe = And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type))));
        var count = ListCount(owner);
        if (property.Arguments.IsEmpty)
        { return new(count, safe, FrontendSubsetClassification.Exact); }
        var index = LowerClause(property.Arguments[0].Value, state, depth + 1);
        if (!index.Classification.IsExact)
        { return Failed(property, index.Classification.Abstention); }
        safe = And(safe, And(index.SafeCondition, And(
            _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index.Value, _factory.Integer(0)),
            _factory.Binary(IrBinaryOperator.LessThan, index.Value, count))));
        return new(_factory.PureOpaque(ListField("value", _context.Type(property.Type)), owner, index.Value), safe, FrontendSubsetClassification.Exact);
    }

    // List members are classified structurally where the symbol kind
    // carries the distinction: an indexer access is the IsIndexer property
    // (metadata name Item on List`1/IList`1 in System.Private.CoreLib).
    // Count/Insert/GetRange/Add keep their BCL metadata names, pinned by
    // IsListStateDeclaration in TotalLoweringContext.Lists.cs. After that
    // gate the reachable members are exactly these (constructors have no
    // instance and never reach the dispatch below).
    private enum ListMember { Count, Indexer, Insert, GetRange, Add, Other }

    private static ListMember ClassifyListMember(IMethodSymbol method)
    {
        if (method.AssociatedSymbol is IPropertySymbol { IsIndexer: true })
        { return ListMember.Indexer; }
        return (method.AssociatedSymbol?.Name ?? method.Name) switch
        {
            "Count" => ListMember.Count,
            "Insert" => ListMember.Insert,
            "GetRange" => ListMember.GetRange,
            "Add" => ListMember.Add,
            _ => ListMember.Other
        };
    }

    private TotalBodyValue? FreshCollection(IOperation operation, IrBlockId block, int depth)
    {
        if (ShadowCallSkeleton || CSharpOperationSemantics.EmptyCreationConstructor(operation) is not { } constructor)
        { return null; }
        var type = constructor.ContainingType;
        var map = CSharpOperationSemantics.IsFrameworkKeyedMapType(type);
        var set = CSharpOperationSemantics.IsFrameworkSetType(type);
        if (!map && !set && !CSharpOperationSemantics.IsFrameworkSequenceType(type))
        { return null; }
        var copy = !CSharpOperationSemantics.IsParameterlessOrIntCapacityConstructor(constructor) &&
            TotalLoweringContext.IsFreshCollectionCreation(operation, map ? CollectionOriginKind.DefaultMapOrigin : set ? CollectionOriginKind.DefaultSetOrigin : CollectionOriginKind.ExactSequence);
        if (!copy && !CSharpOperationSemantics.IsParameterlessOrIntCapacityConstructor(constructor))
        { return null; }
        ImmutableArray<IrTerm> values = [];
        if (operation is IObjectCreationOperation { Arguments.Length: 1 } creation)
        {
            var capacity = LowerBodyValue(creation.Arguments[0].Value, block, depth + 1);
            if (!capacity.Classification.IsExact)
            { return Approximate(operation, capacity.Continuation, capacity.Classification.Abstention); }
            capacity = Pin(operation, capacity);
            values = [capacity.Value];
            block = capacity.Continuation;
        }
        if (!map || !values.IsEmpty)
        {
            block = ListRuntimeEffects(operation, constructor, values, values.IsEmpty ? _factory.Boolean(false) :
                copy ? _factory.Binary(IrBinaryOperator.Equal, values[0], _factory.Null(values[0].Type)) :
                _factory.Binary(IrBinaryOperator.LessThan, values[0], _factory.Integer(0)), block, initialization: true);
        }
        if (!map && !set)
        {
            var allocatedList = AllocateValue(operation, block);
            if (!copy)
            { return allocatedList; }
            var copied = ListCopySlots(operation, AsObject(values[0]), AsObject(allocatedList.Value), ListField("value", _context.Type(type.TypeArguments[0])),
                _factory.Integer(0), ListCount(AsObject(values[0])), reverse: false, allocatedList.Continuation);
            _builder!.FieldStore(copied, _context.Site(operation), IrWriteRegion.Field, AsObject(allocatedList.Value),
                ListField("count", _factory.IntegerType), ListCount(AsObject(values[0])));
            return new(allocatedList.Value, copied, FrontendSubsetClassification.Exact);
        }
        var key = _context.KnownValueType(type.TypeArguments[0]) ?? type.TypeArguments[0];
        if (!(map ? CSharpOperationSemantics.IsComparisonIntegerType(key) : CSharpOperationSemantics.IsHashSetPrimitiveElement(key)))
        { block = EmitOpaqueCall(operation, constructor, values, block, null, IrOpaqueCallEffects.All).Continuation; }
        var allocated = AllocateValue(operation, block);
        var comparer = map ? DictionaryField("default-comparer", _factory.BooleanType) : HashSetField("default-comparer", _factory.BooleanType);
        _builder!.FieldStore(allocated.Continuation, _context.Site(operation), IrWriteRegion.Field, AsObject(allocated.Value),
            comparer, _factory.Boolean(true));
        return allocated;
    }

    private TotalBodyValue? ListBody(IOperation operation, IrBlockId block, int depth, IPropertyReferenceOperation? compoundTarget = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return null; }
        var assigned = compoundTarget != null ? operation : (operation as ISimpleAssignmentOperation)?.Value;
        var access = compoundTarget ?? operation switch
        {
            ISimpleAssignmentOperation { IsRef: false } assignment => assignment.Target,
            IIncrementOrDecrementOperation { Target: IImplicitIndexerReferenceOperation target } => target,
            ICompoundAssignmentOperation { Target: IImplicitIndexerReferenceOperation target } => target,
            _ => operation
        };
        var fromEnd = access as IImplicitIndexerReferenceOperation;
        var invocation = access as IInvocationOperation;
        var property = access as IPropertyReferenceOperation;
        var item = property?.Property ?? fromEnd?.IndexerSymbol as IPropertySymbol;
        var method = invocation?.TargetMethod ?? (assigned == null ? item?.GetMethod : item?.SetMethod);
        var instance = invocation?.Instance ?? property?.Instance ?? fromEnd?.Instance;
        if (method == null || instance == null)
        { return null; }
        var knownElement = _context.KnownValueType(method.ContainingType.TypeArguments.FirstOrDefault());
        if (!CSharpOperationSemantics.IsListStateMember(method, knownElement) ||
            !CSharpOperationSemantics.IsConcreteListStateMember(method, knownElement) && !_context.IsExactList(instance))
        { return null; }
        var offset = SliceBound(fromEnd?.Argument);
        if (fromEnd != null && (offset is not { FromEnd: true } || fromEnd.LengthSymbol is not IPropertySymbol { GetMethod: { } length } ||
            !CSharpOperationSemantics.IsListStateMember(length) || operation == fromEnd && !IsByRefPropertyValueUse(fromEnd, isReadOnlyRef: false) ||
            operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation &&
                !IsLanguageOperator(operation as IIncrementOrDecrementOperation, operation as ICompoundAssignmentOperation)))
        { return null; }
        var receiver = LowerBodyValue(instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(operation, receiver);
        block = receiver.Continuation;
        var owner = AsObject(receiver.Value);
        var count = ListCount(owner);
        var arguments = invocation?.Arguments ?? property?.Arguments ?? [];
        var valueBuffer = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        valueBuffer.Count = valueBuffer.Capacity;
        if (offset is { } bound)
        {
            var value = LowerBodyValue(bound.Value, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            // ^n reads Count before the RHS. The setter checks the pinned index against the current count.
            block = CheckReceiver(access, receiver.Value, value.Continuation);
            valueBuffer[0] = Pin(access, Offset(value.Value, bound.FromEnd, count), block);
        }
        foreach (var argument in arguments.OrderBy(argument => argument.Syntax.SpanStart))
        {
            var value = LowerBodyValue(argument.Value, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            value = Pin(operation, value);
            valueBuffer[argument.Parameter!.Ordinal] = value.Value;
            block = value.Continuation;
        }
        if (assigned != null)
        {
            var value = LowerBodyValue(assigned, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            valueBuffer[valueBuffer.Count - 1] = value.Value;
            block = value.Continuation;
        }
        var values = valueBuffer.MoveToImmutable();
        if (fromEnd == null)
        { block = CheckReceiver(operation, receiver.Value, block); }
        var asksObject = CollectionStoreAsksObject(method, assigned, arguments);
        if (asksObject && !AllowOpaqueCalls)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var countField = ListField("count", _factory.IntegerType);
        var member = ClassifyListMember(method);
        if (member == ListMember.Count)
        { return new(count, block, FrontendSubsetClassification.Exact); }
        var valueType = _context.Type(method.ContainingType.TypeArguments[0]);
        var contents = ListField("value", valueType);
        if (member is ListMember.Insert or ListMember.GetRange)
        {
            var result = ListRangeBody(operation, method, owner, values, member, contents, countField, count, block);
            return asksObject ? new(result.Value, AskObject(operation, values[1], result.Continuation), result.Classification) : result;
        }
        if (member == ListMember.Add)
        {
            var previous = Pin(operation, new(count, block, FrontendSubsetClassification.Exact));
            var added = _context.BridgeValue(values[0], valueType);
            block = ListRuntimeEffects(operation, method, [owner, added],
                _factory.Binary(IrBinaryOperator.Equal, previous.Value, _factory.Integer(int.MaxValue)), previous.Continuation);
            _builder!.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, contents, added, previous.Value);
            _builder.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, countField,
                _factory.Binary(IrBinaryOperator.Add, previous.Value, _factory.Integer(1)));
            return new(_factory.Boolean(false), asksObject ? AskObject(operation, values[0], block) : block, FrontendSubsetClassification.Exact);
        }
        if (member != ListMember.Indexer)
        { return null; }
        var itemResult = ListItem(item!, operation, owner, values[0], count, contents, assigned == null ? null : values[1], block);
        if (fromEnd != null && operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation)
        {
            var old = Pin(access, itemResult.Value, itemResult.Continuation);
            var next = UpdateValue(operation, old, itemResult.Continuation, depth);
            if (!next.Classification.IsExact)
            { return next; }
            var write = ListItem(item!, operation, owner, values[0], count, contents, Pin(operation, next.Value, next.Continuation), next.Continuation);
            return write.Classification.IsExact ? MutationResult(operation, old, write.Value, write.Continuation) : write;
        }
        return asksObject ? new(itemResult.Value, AskObject(operation, values[1], itemResult.Continuation), itemResult.Classification) : itemResult;
    }

    private TotalBodyValue ListItem(IPropertySymbol property, IOperation operation, IrTerm owner, IrTerm index,
        IrTerm count, IrMemberId contents, IrTerm? assigned, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(contents.IsDefault, nameof(contents));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var outside = _factory.Binary(IrBinaryOperator.OrElse,
            _factory.Binary(IrBinaryOperator.LessThan, index, _factory.Integer(0)),
            _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index, count));
        block = ArrayInterfaceBoundsEffects(property, operation, index, outside, block);
        if (assigned != null)
        {
            var stored = _context.BridgeValue(assigned, _context.Type(property.Type));
            _builder!.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, contents, stored, index);
            return new(stored, block, FrontendSubsetClassification.Exact);
        }
        return new(_factory.PureOpaque(contents, owner, index), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue ListRangeBody(IOperation operation, IMethodSymbol method, IrTerm owner, ImmutableArray<IrTerm> values,
        ListMember member, IrMemberId contents, IrMemberId countField, IrTerm count, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(contents.IsDefault, nameof(contents));
        RepositoryParameterGuard.ThrowIfInvalid(countField.IsDefault, nameof(countField));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var previous = Pin(operation, new(count, block, FrontendSubsetClassification.Exact));
        count = previous.Value;
        block = previous.Continuation;
        var index = values[0];
        block = ListRangeBounds(operation, method, owner, values,
            _factory.Binary(IrBinaryOperator.LessThan, index, _factory.Integer(0)), IrExceptionKind.ArgumentOutOfRange, block);
        if (member == ListMember.Insert)
        {
            var inserted = _context.BridgeValue(values[1], _factory.GetMemberInfo(contents).ReturnType);
            block = ListRangeBounds(operation, method, owner, values,
                _factory.Binary(IrBinaryOperator.GreaterThan, index, count), IrExceptionKind.ArgumentOutOfRange, block);
            block = ListRuntimeEffects(operation, method, [owner, values[0], inserted],
                _factory.Binary(IrBinaryOperator.Equal, count, _factory.Integer(int.MaxValue)), block);
            var done = ListCopySlots(operation, owner, owner, contents, index, count, reverse: true, block);
            _builder!.FieldStore(done, site, IrWriteRegion.Field, owner, contents, inserted, index);
            _builder.FieldStore(done, site, IrWriteRegion.Field, owner, countField,
                _factory.Binary(IrBinaryOperator.Add, count, _factory.Integer(1)));
            return new(_factory.Boolean(false), done, FrontendSubsetClassification.Exact);
        }
        var length = values[1];
        block = ListRangeBounds(operation, method, owner, values,
            _factory.Binary(IrBinaryOperator.LessThan, length, _factory.Integer(0)), IrExceptionKind.ArgumentOutOfRange, block);
        block = ListRangeBounds(operation, method, owner, values,
            _factory.Binary(IrBinaryOperator.LessThan, _factory.Binary(IrBinaryOperator.Subtract, count, index), length),
            IrExceptionKind.Argument, block);
        block = ListRuntimeEffects(operation, method, [owner, .. values], _factory.Boolean(false), block, initialization: true);
        var allocated = AllocateValue(operation, block);
        var destination = AsObject(allocated.Value);
        block = allocated.Continuation;
        var copied = ListCopySlots(operation, owner, destination, contents, index, length, reverse: false, block);
        _builder!.FieldStore(copied, site, IrWriteRegion.Field, destination, countField, length);
        return new(allocated.Value, copied, FrontendSubsetClassification.Exact);
    }

    private IrBlockId ListCopySlots(IOperation operation, IrTerm source, IrTerm destination, IrMemberId contents,
        IrTerm index, IrTerm extent, bool reverse, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(contents.IsDefault, nameof(contents));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var cursor = _context.Temporary(_factory.IntegerType);
        _builder!.Assign(block, site, cursor, reverse ? extent : _factory.Integer(0));
        var done = _builder.CreateBlock("list:copy-done");
        var position = _factory.Variable(cursor);
        var condition = _factory.Binary(reverse ? IrBinaryOperator.GreaterThan : IrBinaryOperator.LessThan,
            position, reverse ? index : extent);
        var previous = _factory.Binary(IrBinaryOperator.Subtract, position, _factory.Integer(1));
        var from = reverse ? previous : _factory.Binary(IrBinaryOperator.Add, index, position);
        var next = reverse ? previous : _factory.Binary(IrBinaryOperator.Add, position, _factory.Integer(1));
        for (var peeled = 0; peeled < 4; peeled++)
        {
            var copy = _builder.CreateBlock("list:copy-prefix");
            var continuation = _builder.CreateBlock("list:copy-prefix-next");
            _builder.Branch(block, site, condition, copy, done);
            _builder.FieldStore(copy, site, IrWriteRegion.Field, destination, contents,
                _factory.PureOpaque(contents, source, from), position);
            _builder.Assign(copy, site, cursor, next);
            _builder.Goto(copy, site, continuation);
            block = continuation;
        }
        var test = _builder.CreateBlock("list:copy-test");
        var remaining = _builder.CreateBlock("list:copy-remaining");
        _builder.Goto(block, site, test);
        _builder.Branch(test, site, condition, remaining, done);
        _builder.FieldStore(remaining, site, IrWriteRegion.Field, destination, contents,
            _factory.PureOpaque(contents, source, from), position);
        _builder.Assign(remaining, site, cursor, next);
        _builder.Goto(remaining, site, test);
        return done;
    }
    private IrBlockId ListRangeBounds(IOperation operation, IMethodSymbol method, IrTerm owner, ImmutableArray<IrTerm> values,
        IrTerm outside, IrExceptionKind fault, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var invalid = _builder!.CreateBlock("list:range-invalid");
        var valid = _builder.CreateBlock("list:range-valid");
        _builder.Branch(block, site, outside, invalid, valid);
        ImmutableArray<IrTerm> arguments = [owner, .. values];
        var member = OpaqueCallMember(method, arguments, method.ReturnsVoid ? _factory.BooleanType : _context.Type(method.ReturnType), out var display);
        _builder.CallSnapshot(invalid, _context.OpaqueCallSite(operation, IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient, int.MaxValue), display + ":bounds"), null, member, null, arguments);
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(invalid, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        invalid = ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.Unknown, _factory.Variable(throws))], FrontendSubsetClassification.Exact), invalid).Continuation;
        _builder.Throw(invalid, site, fault, ExceptionTarget?.Invoke(fault, site) ?? _exceptionalExit);
        return valid;
    }

    private IrBlockId ListRuntimeEffects(IOperation operation, IMethodSymbol method, ImmutableArray<IrTerm> values, IrTerm full, IrBlockId block, bool initialization = false)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var fails = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, fails);
        var failure = _builder.CreateBlock("list:growth-failure");
        var normal = _builder.CreateBlock("list:growth-normal");
        _builder.Branch(block, site, _factory.Binary(IrBinaryOperator.OrElse, _factory.Variable(fails),
            full), failure, normal);
        var effects = EmitOpaqueCall(operation, method, values, failure, null,
            OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All).Continuation;
        _builder.Throw(effects, site, IrExceptionKind.Unknown,
            ExceptionTarget?.Invoke(IrExceptionKind.Unknown, site) ?? _exceptionalExit);
        var grows = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(normal, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, grows);
        var allocation = _builder.CreateBlock("list:growth-allocation");
        var continuation = _builder.CreateBlock("list:grown");
        _builder.Branch(normal, site, _factory.Variable(grows), allocation, continuation);
        _builder.Allocate(allocation, site, _factory.ObjectType);
        if (initialization)
        { _builder.Write(allocation, site, IrWriteRegion.Static); }
        _builder.Goto(allocation, site, continuation);
        return continuation;
    }
}
