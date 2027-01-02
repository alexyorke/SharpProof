namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrMemberId LinearField(string prefix, string name, IrTypeId value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(value.IsDefault, nameof(value));
        var identity = _factory.InternExternalIdentity((prefix, name, value), EqualityComparer<(string, string, IrTypeId)>.Default);
        return _factory.GetOrCreateMember(identity, _factory.ObjectType, IrFieldSites.Prefix + prefix + ":" + name, value,
            false, name == "value" ? [_factory.IntegerType] : []);
    }

    private IrTerm MaskNonNegative(IrTerm value)
    {
        return _factory.Binary(IrBinaryOperator.BitwiseAnd, value, _factory.Integer(int.MaxValue));
    }

    private GuardedExpression? QueueClause(IPropertyReferenceOperation property, TotalParameterState state, int depth)
        => StackClause(property, state, depth);

    private GuardedExpression? StackClause(IPropertyReferenceOperation property, TotalParameterState state, int depth)
    {
        if (property.Instance is not { } instance || property.Property.GetMethod is not { } getter)
        { return null; }
        var isQueue = CSharpOperationSemantics.IsFrameworkFifoQueueType(getter.ContainingType);
        if (!CSharpOperationSemantics.IsLinearCollectionStateMember(getter, isQueue, null))
        { return null; }
        var receiver = LowerClause(instance, state, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Failed(property, receiver.Classification.Abstention); }
        var prefix = isQueue ? "queue" : "stack";
        var count = MaskNonNegative(_factory.PureOpaque(LinearField(prefix, "count", _factory.IntegerType), AsObject(receiver.Value)));
        return new(count, And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type)))),
            FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? QueueBody(IOperation operation, IrBlockId block, int depth)
        => StackBody(operation, block, depth);

    private TotalBodyValue? StackBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return null; }
        var creation = operation as IObjectCreationOperation;
        var invocation = operation as IInvocationOperation;
        var property = operation as IPropertyReferenceOperation;
        var method = creation?.Constructor ?? invocation?.TargetMethod ?? property?.Property.GetMethod;
        var instance = invocation?.Instance ?? property?.Instance;
        var knownElement = method == null ? null : _context.KnownValueType(method.ContainingType.TypeArguments.FirstOrDefault());
        var isQueue = method != null && CSharpOperationSemantics.IsFrameworkFifoQueueType(method.ContainingType);
        var admitted = method != null && CSharpOperationSemantics.IsLinearCollectionStateMember(method, isQueue, knownElement);
        if (method == null || creation == null && instance == null || !admitted ||
            creation?.Initializer is { Initializers.IsEmpty: false })
        { return null; }
        TotalBodyValue? receiver = null;
        if (creation == null)
        {
            receiver = LowerBodyValue(instance!, block, depth + 1);
            if (!receiver.Value.Classification.IsExact)
            { return Approximate(operation, receiver.Value.Continuation, receiver.Value.Classification.Abstention); }
            receiver = Pin(operation, receiver.Value);
            block = receiver.Value.Continuation;
        }
        var arguments = creation?.Arguments ?? invocation?.Arguments ?? property!.Arguments;
        var valueBuffer = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length);
        valueBuffer.Count = arguments.Length;
        foreach (var argument in arguments.OrderBy(argument => argument.Syntax.SpanStart))
        {
            var value = LowerBodyValue(argument.Value, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            value = Pin(operation, value);
            valueBuffer[argument.Parameter!.Ordinal] = value.Value;
            block = value.Continuation;
        }
        var values = valueBuffer.MoveToImmutable();
        if (creation != null)
        {
            block = ListRuntimeEffects(operation, method, values, values.Length == 0 ? _factory.Boolean(false) :
                _factory.Binary(IrBinaryOperator.LessThan, values[0], _factory.Integer(0)), block, initialization: true);
            return AllocateValue(operation, block);
        }
        block = CheckReceiver(operation, receiver!.Value.Value, block);
        var asksObject = CollectionStoreAsksObject(method, null, arguments);
        if (asksObject && !AllowOpaqueCalls)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var prefix = isQueue ? "queue" : "stack";
        var owner = AsObject(receiver.Value.Value);
        var countField = LinearField(prefix, "count", _factory.IntegerType);
        var headField = LinearField(prefix, "head", _factory.IntegerType);
        var count = MaskNonNegative(_factory.PureOpaque(countField, owner));
        var name = method.AssociatedSymbol?.Name ?? method.Name;
        if (name == "Count")
        { return new(count, block, FrontendSubsetClassification.Exact); }
        if (method.ReturnsVoid && arguments.IsEmpty)
        {
            _builder!.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, countField, _factory.Integer(0));
            _builder.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, headField, _factory.Integer(0));
            return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
        }
        var oldCount = Pin(operation, new(count, block, FrontendSubsetClassification.Exact));
        block = oldCount.Continuation;
        var pinnedHead = default(TotalBodyValue);
        if (isQueue)
        { pinnedHead = Pin(operation, new(MaskNonNegative(_factory.PureOpaque(headField, owner)), block, FrontendSubsetClassification.Exact)); block = pinnedHead.Continuation; }
        var contents = LinearField(prefix, "value", _context.Type(method.ContainingType.TypeArguments[0]));
        if (method.ReturnsVoid)
        {
            block = ListRuntimeEffects(operation, method, [owner, values[0]],
                _factory.Binary(IrBinaryOperator.Equal, oldCount.Value, _factory.Integer(int.MaxValue)), block);
            var slot = isQueue ? MaskNonNegative(_factory.Binary(IrBinaryOperator.Add, pinnedHead.Value, oldCount.Value)) : oldCount.Value;
            _builder!.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, contents, values[0], slot);
            _builder.FieldStore(block, _context.Site(operation), IrWriteRegion.Field, owner, countField,
                _factory.Binary(IrBinaryOperator.Add, oldCount.Value, _factory.Integer(1)));
            return new(_factory.Boolean(false), asksObject ? AskObject(operation, values[0], block) : block, FrontendSubsetClassification.Exact);
        }
        block = LinearExceptionalPath(operation, method, [owner],
            _factory.Binary(IrBinaryOperator.Equal, oldCount.Value, _factory.Integer(0)), block, prefix);
        var index = isQueue ? pinnedHead.Value : _factory.Binary(IrBinaryOperator.Subtract, oldCount.Value, _factory.Integer(1));
        var popped = Pin(operation, new(_factory.PureOpaque(contents, owner, index), block, FrontendSubsetClassification.Exact));
        if (name != "Peek")
        {
            if (isQueue)
            {
                _builder!.FieldStore(popped.Continuation, _context.Site(operation), IrWriteRegion.Field, owner, headField,
                    MaskNonNegative(_factory.Binary(IrBinaryOperator.Add, pinnedHead.Value, _factory.Integer(1))));
            }
            _builder!.FieldStore(popped.Continuation, _context.Site(operation), IrWriteRegion.Field, owner, countField,
                _factory.Binary(IrBinaryOperator.Subtract, oldCount.Value, _factory.Integer(1)));
        }
        return popped;
    }

    private IrBlockId LinearExceptionalPath(IOperation operation, IMethodSymbol method, ImmutableArray<IrTerm> values, IrTerm invalid, IrBlockId block, string prefix)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var failure = _builder!.CreateBlock(prefix + ":invalid");
        var normal = _builder.CreateBlock(prefix + ":normal");
        var site = _context.Site(operation);
        _builder.Branch(block, site, invalid, failure, normal);
        var effects = EmitOpaqueCall(operation, method, values, failure, null,
            OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All).Continuation;
        _builder.Throw(effects, site, IrExceptionKind.Unknown,
            ExceptionTarget?.Invoke(IrExceptionKind.Unknown, site) ?? _exceptionalExit);
        return normal;
    }
}
