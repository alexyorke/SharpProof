namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrMemberId HashSetField(string name, IrTypeId value, IrTypeId? key = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(value.IsDefault, nameof(value));
        var identity = _factory.InternExternalIdentity(("hash-set", name, value, key),
            EqualityComparer<(string, string, IrTypeId, IrTypeId?)>.Default);
        return _factory.GetOrCreateMember(identity, _factory.ObjectType, IrFieldSites.Prefix + "hash-set:" + name,
            value, false, key is { } index ? [index] : []);
    }

    private bool IsAdmittedHashSetMember(IMethodSymbol method, IOperation instance)
    {
        var element = _context.KnownValueType(method.ContainingType.TypeArguments.FirstOrDefault());
        return CSharpOperationSemantics.IsHashSetStateMember(method, element) &&
            (method.AssociatedSymbol is IPropertySymbol && method.ContainingType.TypeKind == TypeKind.Class ||
                _context.IsDefaultHashSetOrigin(instance));
    }

    private GuardedExpression? HashSetClause(IOperation operation, TotalParameterState state, int depth)
    {
        if (operation is not IPropertyReferenceOperation { Property.GetMethod: { } method, Instance: { } instance } ||
            !IsAdmittedHashSetMember(method, instance))
        { return null; }
        var receiver = LowerClause(instance, state, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Failed(operation, receiver.Classification.Abstention); }
        var owner = AsObject(receiver.Value);
        var safe = And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type))));
        return new(HashSetCount(owner), safe, FrontendSubsetClassification.Exact);
    }

    private IrOpaqueTerm HashSetCount(IrTerm owner)
    {
        return _factory.PureOpaque(HashSetField("count", _factory.IntegerType), owner);
    }

    private TotalBodyValue? HashSetBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return null; }
        var invocation = operation as IInvocationOperation;
        var property = operation as IPropertyReferenceOperation;
        var method = invocation?.TargetMethod ?? property?.Property.GetMethod;
        var instance = invocation?.Instance ?? property?.Instance;
        if (method == null || instance == null || !IsAdmittedHashSetMember(method, instance))
        { return null; }
        var receiver = LowerBodyValue(instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(operation, receiver);
        var owner = AsObject(receiver.Value);
        if (method.AssociatedSymbol is IPropertySymbol)
        {
            block = CheckReceiver(operation, receiver.Value, receiver.Continuation);
            return new(HashSetCount(owner), block, FrontendSubsetClassification.Exact);
        }
        var key = LowerBodyValue(invocation!.Arguments[0].Value, receiver.Continuation, depth + 1);
        if (!key.Classification.IsExact)
        { return Approximate(operation, key.Continuation, key.Classification.Abstention); }
        key = Pin(operation, key);
        block = CheckReceiver(operation, receiver.Value, key.Continuation);
        var site = _context.Site(operation);
        var primitive = _builder!.CreateBlock("hash-set:default-comparer");
        var custom = _builder.CreateBlock("hash-set:unknown-comparer");
        var done = _builder.CreateBlock("hash-set:comparer-joined");
        _builder.Branch(block, site, _factory.PureOpaque(HashSetField("default-comparer", _factory.BooleanType), owner), primitive, custom);
        var modeled = DefaultHashSetState(operation, method, owner, key.Value, primitive);
        var opaque = EmitOpaqueCall(operation, method, [owner, key.Value], custom, null, IrOpaqueCallEffects.All);
        var result = _context.Temporary(_factory.BooleanType);
        if (!method.ReturnsVoid)
        { _builder.Assign(modeled.Continuation, site, result, modeled.Value); }
        _builder.Goto(modeled.Continuation, site, done);
        if (!method.ReturnsVoid)
        { _builder.Assign(opaque.Continuation, site, result, opaque.Value); }
        _builder.Goto(opaque.Continuation, site, done);
        return new(method.ReturnsVoid ? _factory.Integer(0) : _factory.Variable(result), done, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue DefaultHashSetState(IOperation operation, IMethodSymbol method, IrTerm owner, IrTerm key, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        block = ListRuntimeEffects(operation, method, [owner, key], _factory.Boolean(false), block, initialization: true);
        var lookup = key.Type == _factory.BooleanType ? _factory.Conditional(key, _factory.Integer(1), _factory.Integer(0)) : key;
        var membership = HashSetField("present", _factory.BooleanType, lookup.Type);
        var present = _factory.PureOpaque(membership, owner, lookup);
        if (method.Name == "Contains")
        { return new(present, block, FrontendSubsetClassification.Exact); }
        var site = _context.Site(operation);
        var changed = _builder!.CreateBlock("hash-set:changed");
        var unchanged = _builder.CreateBlock("hash-set:unchanged");
        var done = _builder.CreateBlock("hash-set:stored");
        var adding = method.Name == "Add";
        _builder.Branch(block, site, present, adding ? unchanged : changed, adding ? changed : unchanged);
        if (adding)
        {
            changed = ListRuntimeEffects(operation, method, [owner, key],
                _factory.Binary(IrBinaryOperator.Equal, HashSetCount(owner), _factory.Integer(int.MaxValue)), changed);
        }
        _builder.FieldStore(changed, site, IrWriteRegion.Field, owner, HashSetField("count", _factory.IntegerType),
            _factory.Binary(adding ? IrBinaryOperator.Add : IrBinaryOperator.Subtract, HashSetCount(owner), _factory.Integer(1)));
        _builder.FieldStore(changed, site, IrWriteRegion.Field, owner, membership, _factory.Boolean(adding), lookup);
        var result = _context.Temporary(_factory.BooleanType);
        _builder.Assign(changed, site, result, _factory.Boolean(true));
        _builder.Goto(changed, site, done);
        _builder.Assign(unchanged, site, result, _factory.Boolean(false));
        _builder.Goto(unchanged, site, done);
        return new(_factory.Variable(result), done, FrontendSubsetClassification.Exact);
    }
}
