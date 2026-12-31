namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private readonly ImmutableDictionary<(string Name, IrTypeId Value, IrTypeId? Key), IrMemberId>.Builder _dictionaryFields = ImmutableDictionary.CreateBuilder<(string Name, IrTypeId Value, IrTypeId? Key), IrMemberId>();

    private IrMemberId DictionaryField(string name, IrTypeId value, IrTypeId? key = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(value.IsDefault, nameof(value));
        var storage = (name, value, key);
        if (_dictionaryFields.TryGetValue(storage, out var field))
        { return field; }
        field = _factory.GetOrCreateMemberSnapshot(_factory.InternExternalIdentity(("dictionary", name, value, key),
            EqualityComparer<(string, string, IrTypeId, IrTypeId?)>.Default), _factory.ObjectType,
            IrFieldSites.Prefix + "dictionary:" + name, value, false, key is { } index ? [index] : []);
        _dictionaryFields.AddUnique(storage, field);
        return field;
    }

    // Dictionary members are classified structurally where the symbol kind
    // carries the distinction: an indexer access is the IsIndexer property
    // (metadata name Item on Dictionary`2 in System.Private.CoreLib), never
    // a synthesized "Item" literal. Count/ContainsKey/Add keep their BCL
    // metadata names, pinned by IsDictionaryStateDeclaration in
    // TotalLoweringContext.Dictionaries.cs (Count: parameterless Int32
    // property; ContainsKey/Add: void/bool shape over the key/value types).
    private enum DictionaryMember { Count, Indexer, ContainsKey, Add, Other }

    private static DictionaryMember ClassifyDictionaryMember(IMethodSymbol method)
    {
        if (method.AssociatedSymbol is IPropertySymbol { IsIndexer: true })
        { return DictionaryMember.Indexer; }
        return (method.AssociatedSymbol?.Name ?? method.Name) switch
        {
            "Count" => DictionaryMember.Count,
            "ContainsKey" => DictionaryMember.ContainsKey,
            "Add" => DictionaryMember.Add,
            _ => DictionaryMember.Other
        };
    }

    // Shared admission gate for the clause and body dictionary paths: a
    // default-dictionary state member, additionally requiring a default
    // dictionary origin unless the member is the Count property (metadata
    // name Count on Dictionary`2, pinned as above).
    private bool IsAdmittedDictionaryMember(IMethodSymbol method, IOperation instance, ITypeSymbol? knownKey, ITypeSymbol? knownValue)
    {
        return CSharpOperationSemantics.IsDefaultDictionaryStateMember(method, knownKey, knownValue) &&
            (_context.IsDefaultDictionaryOrigin(instance) ||
                method.AssociatedSymbol is IPropertySymbol { Name: "Count" });
    }

    private GuardedExpression? DictionaryClause(IOperation operation, TotalParameterState state, int depth)
    {
        var invocation = operation as IInvocationOperation;
        var property = operation as IPropertyReferenceOperation;
        var method = invocation?.TargetMethod ?? property?.Property.GetMethod;
        var instance = invocation?.Instance ?? property?.Instance;
        if (method == null || instance == null)
        { return null; }
        var keyType = _context.KnownValueType(method.ContainingType.TypeArguments.ElementAtOrDefault(0));
        var valueType = _context.KnownValueType(method.ContainingType.TypeArguments.ElementAtOrDefault(1));
        if (!IsAdmittedDictionaryMember(method, instance, keyType, valueType))
        { return null; }
        var member = ClassifyDictionaryMember(method);
        if (member is not (DictionaryMember.Count or DictionaryMember.Indexer or DictionaryMember.ContainsKey))
        { return null; }
        var receiver = LowerClause(instance, state, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Failed(operation, receiver.Classification.Abstention); }
        var owner = AsObject(receiver.Value);
        var safe = And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type))));
        if (member == DictionaryMember.Count)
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
        return member == DictionaryMember.ContainsKey
            ? new(present, safe, FrontendSubsetClassification.Exact)
            : new(_factory.PureOpaque(DictionaryField("value", _context.Type(method.ReturnType), key.Value.Type), owner, key.Value),
                And(safe, present), FrontendSubsetClassification.Exact);
    }

    private IrBlockId DictionaryInitialization(IOperation operation, IMethodSymbol method, ImmutableArray<IrTerm> values, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var source = _factory.GetOperationInfo(_context.Site(operation)).SourceSpan;
        var keyType = _context.KnownValueType(method.ContainingType.TypeArguments[0]) ?? method.ContainingType.TypeArguments[0];
        var site = _factory.CreateOperation(IrOpaqueCallSite.DictionaryInitialization(keyType.SpecialType.ToString()), source);
        var initialize = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, initialize);
        var effects = _builder.CreateBlock("dictionary:framework-initialization");
        var initialized = _builder.CreateBlock("dictionary:initialized");
        _builder.Branch(block, site, _factory.Variable(initialize), effects, initialized);
        var member = OpaqueCallMember(method, values, _factory.BooleanType, out var display);
        _builder.CallSnapshot(effects, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All & ~IrOpaqueCallEffects.Writes,
            display + ":primitive-runtime-initialization"), null, member, null, values);
        _builder.Write(effects, site, IrWriteRegion.Static);
        _builder.Allocate(effects, site, _factory.ObjectType);
        _builder.Goto(effects, site, initialized);
        var fails = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(initialized, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, fails);
        return ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.Unknown, _factory.Variable(fails))], FrontendSubsetClassification.Exact), initialized).Continuation;
    }

    private TotalBodyValue? DictionaryBody(IOperation operation, IrBlockId block, int depth, IPropertyReferenceOperation? compoundTarget = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return null; }
        if (CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation))
        {
            var constructor = CSharpOperationSemantics.EmptyCreationConstructor(operation)!;
            var creationArguments = (operation as IObjectCreationOperation)?.Arguments ?? [];
            var constructorValuesBuilder = ImmutableArray.CreateBuilder<IrTerm>(creationArguments.Length);
            constructorValuesBuilder.Count = creationArguments.Length;
            foreach (var argument in creationArguments.OrderBy(argument => argument.Syntax.SpanStart))
            {
                var value = LowerBodyValue(argument.Value, block, depth + 1);
                if (!value.Classification.IsExact)
                { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
                value = Pin(operation, value);
                constructorValuesBuilder[argument.Parameter!.Ordinal] = value.Value;
                block = value.Continuation;
            }
            var constructorValues = constructorValuesBuilder.ToImmutable();
            if (constructorValues.Length != 0)
            {
                block = ListRuntimeEffects(operation, constructor, constructorValues,
                    _factory.Binary(IrBinaryOperator.LessThan, constructorValues[0], _factory.Integer(0)), block, initialization: true);
            }
            var constructorKey = _context.KnownValueType(constructor.ContainingType.TypeArguments[0]) ?? constructor.ContainingType.TypeArguments[0];
            if (!CSharpOperationSemantics.IsComparisonIntegerType(constructorKey))
            {
                block = EmitOpaqueCall(operation, constructor, constructorValues, block, null, IrOpaqueCallEffects.All).Continuation;
            }
            var allocated = AllocateValue(operation, block);
            _builder!.FieldStore(allocated.Continuation, _context.Site(operation), IrWriteRegion.Field, AsObject(allocated.Value),
                DictionaryField("default-comparer", _factory.BooleanType), _factory.Boolean(true));
            return allocated;
        }
        var assigned = compoundTarget != null ? operation : (operation as ISimpleAssignmentOperation)?.Value;
        var access = compoundTarget ?? (operation is ISimpleAssignmentOperation assignment ? assignment.Target : operation);
        var invocation = access as IInvocationOperation;
        var property = access as IPropertyReferenceOperation;
        var method = invocation?.TargetMethod ?? (assigned == null ? property?.Property.GetMethod : property?.Property.SetMethod);
        var instance = invocation?.Instance ?? property?.Instance;
        if (method == null || instance == null)
        { return null; }
        var knownKey = _context.KnownValueType(method.ContainingType.TypeArguments.ElementAtOrDefault(0));
        var knownValue = _context.KnownValueType(method.ContainingType.TypeArguments.ElementAtOrDefault(1));
        if (!IsAdmittedDictionaryMember(method, instance, knownKey, knownValue))
        { return null; }
        var member = ClassifyDictionaryMember(method);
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
        var count = DictionaryField("count", _factory.IntegerType);
        if (member == DictionaryMember.Count)
        { return new(_factory.PureOpaque(count, owner), block, FrontendSubsetClassification.Exact); }
        if (_context.IsDefaultDictionary(instance))
        { return DefaultDictionaryState(operation, method, owner, values, member, assigned != null, block); }

        var site = _context.Site(operation);
        var primitive = _builder!.CreateBlock("dictionary:default-comparer");
        var custom = _builder.CreateBlock("dictionary:unknown-comparer");
        var done = _builder.CreateBlock("dictionary:comparer-joined");
        _builder.Branch(block, site, _factory.PureOpaque(DictionaryField("default-comparer", _factory.BooleanType), owner), primitive, custom);
        var modeled = DefaultDictionaryState(operation, method, owner, values, member, assigned != null, primitive);
        var opaque = EmitOpaqueCall(operation, method, [owner, .. values], custom, null, IrOpaqueCallEffects.All);
        var result = _context.Temporary(modeled.Value.Type);
        _builder.Assign(modeled.Continuation, site, result, modeled.Value);
        _builder.Goto(modeled.Continuation, site, done);
        _builder.Assign(opaque.Continuation, site, result,
            assigned != null ? values[values.Length - 1] : method.ReturnsVoid ? _factory.Boolean(false) : opaque.Value);
        _builder.Goto(opaque.Continuation, site, done);
        return new(_factory.Variable(result), done, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue DefaultDictionaryState(IOperation operation, IMethodSymbol method, IrTerm owner, ImmutableArray<IrTerm> values,
        DictionaryMember member, bool assigned, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var type = method.ContainingType;
        var count = DictionaryField("count", _factory.IntegerType);
        var keyType = _context.Type(type.TypeArguments[0]);
        var valueType = _context.Type(type.TypeArguments[1]);
        var membership = DictionaryField("present", _factory.BooleanType, keyType);
        var contents = DictionaryField("value", valueType, keyType);
        block = DictionaryInitialization(operation, method, values, block);
        var key = values[0];
        var present = _factory.PureOpaque(membership, owner, key);
        if (member == DictionaryMember.ContainsKey)
        { return new(present, block, FrontendSubsetClassification.Exact); }
        var site = _context.Site(operation);
        if (member == DictionaryMember.Indexer && !assigned)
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
        if (member == DictionaryMember.Add)
        {
            var opaque = EmitOpaqueCall(operation, method, [owner, key, valueToStore], existing, null, IrOpaqueCallEffects.All);
            _builder.Goto(opaque.Continuation, site, continuation);
        }
        else
        {
            _builder.FieldStore(existing, site, IrWriteRegion.Field, owner, contents, valueToStore, key);
            _builder.Goto(existing, site, continuation);
        }
        var previousCount = _factory.PureOpaque(count, owner);
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, count,
            _factory.Binary(IrBinaryOperator.Add, previousCount, _factory.Integer(1)));
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, contents, valueToStore, key);
        _builder.FieldStore(insert, site, IrWriteRegion.Field, owner, membership, _factory.Boolean(true), key);
        _builder.Goto(insert, site, continuation);
        return new(!assigned ? _factory.Boolean(false) : valueToStore, continuation, FrontendSubsetClassification.Exact);
    }
}
