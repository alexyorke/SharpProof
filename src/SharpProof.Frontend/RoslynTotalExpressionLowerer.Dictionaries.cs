namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private readonly ImmutableDictionary<(string Prefix, string Name, IrTypeId Value, IrTypeId? Key), IrMemberId>.Builder _keyedFields = ImmutableDictionary.CreateBuilder<(string Prefix, string Name, IrTypeId Value, IrTypeId? Key), IrMemberId>();

    private IrMemberId DictionaryField(string name, IrTypeId value, IrTypeId? key = null)
    { return KeyedField("dictionary", name, value, key); }

    private IrMemberId KeyedField(string prefix, string name, IrTypeId value, IrTypeId? key = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(value.IsDefault, nameof(value));
        var storage = (prefix, name, value, key);
        if (_keyedFields.TryGetValue(storage, out var field))
        { return field; }
        field = _factory.GetOrCreateMemberSnapshot(_factory.InternExternalIdentity((prefix, name, value, key),
            EqualityComparer<(string, string, IrTypeId, IrTypeId?)>.Default), _factory.ObjectType,
            IrFieldSites.Prefix + prefix + ":" + name, value, false, key is { } index ? [index] : []);
        _keyedFields.AddUnique(storage, field);
        return field;
    }

    private bool IsAdmittedKeyedMember(IMethodSymbol method, IOperation instance, bool map)
    {
        var slots = method.ContainingType.TypeArguments;
        var knownKey = _context.KnownValueType(slots.ElementAtOrDefault(0));
        var knownValue = map ? _context.KnownValueType(slots.ElementAtOrDefault(1)) : null;
        return CSharpOperationSemantics.IsKeyedCollectionStateMember(method, map, knownKey, knownValue) &&
            (method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true } &&
                method.ContainingType.TypeKind == TypeKind.Class ||
                (map ? _context.IsDefaultDictionaryOrigin(instance) : _context.IsDefaultHashSetOrigin(instance)));
    }

    private GuardedExpression? DictionaryClause(IOperation operation, TotalParameterState state, int depth)
    {
        var invocation = operation as IInvocationOperation;
        var property = operation as IPropertyReferenceOperation;
        var method = invocation?.TargetMethod ?? property?.Property.GetMethod;
        var instance = invocation?.Instance ?? property?.Instance;
        if (method == null || instance == null || method.ReturnsVoid || !IsAdmittedKeyedMember(method, instance, map: true))
        { return null; }
        var receiver = LowerClause(instance, state, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Failed(operation, receiver.Classification.Abstention); }
        var owner = AsObject(receiver.Value);
        var safe = And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type))));
        if (method.Parameters.IsEmpty)
        {
            return new(_factory.PureOpaque(DictionaryField("count", _factory.IntegerType), owner),
                safe, FrontendSubsetClassification.Exact);
        }
        var argument = (invocation?.Arguments ?? property!.Arguments)[0];
        var key = LowerClause(argument.Value, state, depth + 1);
        if (!key.Classification.IsExact)
        { return Failed(operation, key.Classification.Abstention); }
        safe = And(safe, And(key.SafeCondition,
            _factory.PureOpaque(DictionaryField("default-comparer", _factory.BooleanType), owner)));
        var present = _factory.PureOpaque(DictionaryField("present", _factory.BooleanType, key.Value.Type), owner, key.Value);
        return method.MethodKind == MethodKind.Ordinary
            ? new(present, safe, FrontendSubsetClassification.Exact)
            : new(_factory.PureOpaque(DictionaryField("value", _context.Type(method.ReturnType), key.Value.Type), owner, key.Value),
                And(safe, present), FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? DictionaryBody(IOperation operation, IrBlockId block, int depth, IPropertyReferenceOperation? compoundTarget = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return null; }
        var assigned = compoundTarget != null ? operation : (operation as ISimpleAssignmentOperation)?.Value;
        var access = compoundTarget ?? (operation is ISimpleAssignmentOperation assignment ? assignment.Target : operation);
        var invocation = access as IInvocationOperation;
        var property = access as IPropertyReferenceOperation;
        var method = invocation?.TargetMethod ?? (assigned == null ? property?.Property.GetMethod : property?.Property.SetMethod);
        var instance = invocation?.Instance ?? property?.Instance;
        if (method == null || instance == null || !IsAdmittedKeyedMember(method, instance, map: true))
        { return null; }
        var arguments = invocation?.Arguments ?? property!.Arguments;
        var receiver = LowerBodyValue(instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(operation, receiver);
        block = receiver.Continuation;
        var valueBuffer = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length + (assigned == null ? 0 : 1));
        valueBuffer.Count = valueBuffer.Capacity;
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
            value = Pin(operation, value);
            valueBuffer[valueBuffer.Count - 1] = value.Value;
            block = value.Continuation;
        }
        var values = valueBuffer.MoveToImmutable();
        block = CheckReceiver(operation, receiver.Value, block);
        var owner = AsObject(receiver.Value);
        if (method.Parameters.IsEmpty)
        { return new(_factory.PureOpaque(DictionaryField("count", _factory.IntegerType), owner), block, FrontendSubsetClassification.Exact); }
        if (_context.IsDefaultDictionaryOrigin(instance))
        { return DefaultDictionaryState(operation, method, owner, values, block); }
        return KeyedComparerBody(operation, block, owner, "dictionary", DictionaryField("default-comparer", _factory.BooleanType),
            primitive => DefaultDictionaryState(operation, method, owner, values, primitive),
            custom => EmitOpaqueCall(operation, method, [owner, .. values], custom, null, IrOpaqueCallEffects.All),
            opaqueValue => assigned != null ? values[values.Length - 1] : method.ReturnsVoid ? _factory.Boolean(false) : opaqueValue.Value);
    }

    private TotalBodyValue KeyedComparerBody(IOperation operation, IrBlockId block, IrTerm owner, string name,
        IrMemberId comparerField, Func<IrBlockId, TotalBodyValue> modeled, Func<IrBlockId, TotalBodyValue> opaque,
        Func<TotalBodyValue, IrTerm>? opaqueResult = null, IrTerm? voidResult = null)
    {
        var site = _context.Site(operation);
        var primitive = _builder!.CreateBlock(name + ":default-comparer");
        var custom = _builder.CreateBlock(name + ":unknown-comparer");
        var done = _builder.CreateBlock(name + ":comparer-joined");
        _builder.Branch(block, site, _factory.PureOpaque(comparerField, owner), primitive, custom);
        var modeledValue = modeled(primitive);
        var opaqueValue = opaque(custom);
        var result = _context.Temporary(modeledValue.Value.Type);
        if (voidResult == null)
        {
            _builder.Assign(modeledValue.Continuation, site, result, modeledValue.Value);
            _builder.Assign(opaqueValue.Continuation, site, result, opaqueResult?.Invoke(opaqueValue) ?? opaqueValue.Value);
        }
        _builder.Goto(modeledValue.Continuation, site, done);
        _builder.Goto(opaqueValue.Continuation, site, done);
        return new(voidResult ?? _factory.Variable(result), done, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue DefaultDictionaryState(IOperation operation, IMethodSymbol method, IrTerm owner,
        ImmutableArray<IrTerm> values, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var type = method.ContainingType;
        var keyType = _context.Type(type.TypeArguments[0]);
        var valueType = _context.Type(type.TypeArguments[1]);
        var membership = DictionaryField("present", _factory.BooleanType, keyType);
        var contents = DictionaryField("value", valueType, keyType);
        var primitive = _context.KnownValueType(type.TypeArguments[0]) ?? type.TypeArguments[0];
        block = PrimitiveRuntimeInitialization(operation, method, values,
            IrOpaqueCallSite.DictionaryInitialization(primitive.SpecialType.ToString()), block);
        var key = values[0];
        var present = _factory.PureOpaque(membership, owner, key);
        if (method.MethodKind == MethodKind.Ordinary && !method.ReturnsVoid)
        { return new(present, block, FrontendSubsetClassification.Exact); }
        var site = _context.Site(operation);
        if (method.MethodKind == MethodKind.PropertyGet)
        {
            var found = _builder!.CreateBlock("dictionary:found");
            var missing = _builder.CreateBlock("dictionary:missing");
            var done = _builder.CreateBlock("dictionary:read");
            var result = _context.Temporary(valueType);
            _builder.Branch(block, site, present, found, missing);
            _builder.Assign(found, site, result, _factory.PureOpaque(contents, owner, key));
            _builder.Goto(found, site, done);
            var opaque = EmitOpaqueCall(operation, method, [owner, key], missing, null, IrOpaqueCallEffects.All);
            _builder.Assign(opaque.Continuation, site, result, opaque.Value);
            _builder.Goto(opaque.Continuation, site, done);
            return new(_factory.Variable(result), done, FrontendSubsetClassification.Exact);
        }
        var insert = _builder!.CreateBlock("dictionary:insert");
        var existing = _builder.CreateBlock("dictionary:existing");
        var continuation = _builder.CreateBlock("dictionary:stored");
        _builder.Branch(block, site, present, existing, insert);
        var valueToStore = values[1];
        if (method.MethodKind == MethodKind.Ordinary)
        {
            var opaque = EmitOpaqueCall(operation, method, [owner, key, valueToStore], existing, null, IrOpaqueCallEffects.All);
            _builder.Goto(opaque.Continuation, site, continuation);
        }
        else
        {
            _builder.FieldStore(existing, site, IrWriteRegion.Field, owner, contents, valueToStore, key);
            _builder.Goto(existing, site, continuation);
        }
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, DictionaryField("count", _factory.IntegerType),
            _factory.Binary(IrBinaryOperator.Add, _factory.PureOpaque(DictionaryField("count", _factory.IntegerType), owner), _factory.Integer(1)));
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, contents, valueToStore, key);
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, membership, _factory.Boolean(true), key);
        _builder.Goto(insert, site, continuation);
        return new(method.MethodKind == MethodKind.PropertySet ? valueToStore : _factory.Boolean(false),
            continuation, FrontendSubsetClassification.Exact);
    }
}
