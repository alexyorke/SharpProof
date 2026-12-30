namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? PropertyMutation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var increment = operation as IIncrementOrDecrementOperation;
        var compound = operation as ICompoundAssignmentOperation;
        var captured = compound?.Target as IFlowCaptureReferenceOperation;
        var access = captured == null ? increment?.Target ?? compound?.Target : _context.CapturedProperty(captured);
        if (access is not IPropertyReferenceOperation
            {
                Property: { ReturnsByRef: false, ReturnsByRefReadonly: false, GetMethod: not null, SetMethod: not null } property
            } target)
        { return null; }
        var backing = CSharpOperationSemantics.SetterField(property);
        if (backing != null && (compound == null ||
            !CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(backing), _context.Target.ContainingAssembly, simpleAssignment: true)))
        { return null; }
        // Auto-properties mutate through their backing field above; a static
        // explicit property has no receiver to pin and stores through its setter.
        if (property.IsStatic && backing != null)
        { return null; }
        var userOperator = compound?.OperatorMethod != null && !property.IsIndexer;
        var delegateUpdate = compound != null && !property.IsIndexer && IsDelegateUpdate(compound);
        var appends = compound != null && CSharpOperationSemantics.IsStringAppend(compound);
        var lifted = increment != null && IsLiftedIncrement(increment);
        if (!HasPlainArguments(target.Arguments) ||
            !appends && !lifted && !userOperator && !delegateUpdate && (!IsLanguageOperator(increment, compound) ||
                !CSharpOperationSemantics.IsScalar(property.Type) ||
                _factory.GetTypeInfo(_context.Type(property.Type)).Kind is not (IrTypeKind.Integer or IrTypeKind.Boolean)))
        { return null; }
        var receiver = target.Instance;
        var held = false;
        if (property.IsStatic)
        {
            if (receiver != null)
            { return null; }
        }
        else if (IsImplicitThis(receiver))
        {
            if (!_context.Target.ContainingType.IsReferenceType)
            { return null; }
        }
        else if (receiver is null or IInstanceReferenceOperation || receiver.Type is not { IsReferenceType: true })
        { return null; }
        else
        { held = true; }
        if (RootBody?.Invoke() == false)
        { return null; }
        try
        {
            if (captured == null && held)
            {
                var pinned = PinStoreReceiver(receiver!, block);
                if (!pinned.Classification.IsExact)
                { return Approximate(operation, pinned.Continuation, pinned.Classification.Abstention); }
                block = pinned.Continuation;
            }
            if (captured == null && PinIndexerArguments(operation, target.Arguments, ref block, depth) is { } failed)
            { return failed; }
            // A branching RHS has already evaluated the receiver, arguments and getter.
            var read = captured == null ? LowerBodyValue(target, block, depth + 1)
                : new TotalBodyValue(_factory.Variable(_context.Capture(captured.Id, target.Type)), block, FrontendSubsetClassification.Exact);
            if (!read.Classification.IsExact)
            { return Approximate(operation, read.Continuation, read.Classification.Abstention); }
            var old = Pin(target, read.Value, read.Continuation);
            TotalBodyValue next;
            if (increment is { IsLifted: true })
            { next = LiftedMemberIncrement(increment, old, read.Continuation); }
            else if (increment != null)
            {
                var rule = IncrementRule(increment, old, read.Continuation);
                next = ApplyClassifiedRule(operation, rule, read.Continuation);
            }
            else if (appends)
            { next = AppendString(compound!, old, read.Continuation, depth); }
            else if (compound!.OperatorMethod is { } method)
            {
                // The getter ran before the RHS. Give the operator that value
                // even if the RHS replaces the receiver or writes the property.
                _context.PinOperand(compound.Target, old);
                try
                {
                    next = UserCompound(compound, method, read.Continuation, depth) ??
                        Approximate(operation, read.Continuation, FrontendAbstention.UnsupportedMutation);
                }
                finally
                { _context.ReleaseOperand(compound.Target); }
            }
            else
            {
                var right = LowerBodyValue(compound!.Value, read.Continuation, depth + 1);
                if (!right.Classification.IsExact)
                { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
                next = delegateUpdate
                    ? ApplyDelegateUpdate(compound, old, right)
                    : ApplyClassifiedRule(operation, CompoundRule(compound, old, right.Value, right.Continuation), right.Continuation);
            }
            if (!next.Classification.IsExact)
            { return next; }
            var computed = Pin(operation, next.Value, next.Continuation);
            if (backing != null)
            {
                var owner = held ? _context.PinnedOperand(receiver!) : ImplicitReceiver(receiver);
                Store(next.Continuation, ReceiverWriteSite(operation, receiver), IrWriteRegion.Field, backing, owner, computed);
                return new(computed, next.Continuation, FrontendSubsetClassification.Exact);
            }
            _context.PinOperand(operation, computed);
            TotalBodyValue? stored;
            try
            {
                // A modeled collection getter needs the matching state update. The
                // receiver, arguments and computed value are already pinned.
                stored = (compound != null || increment != null) && property.IsIndexer
                    ? DictionaryBody(operation, next.Continuation, depth, target) ??
                        ListBody(operation, next.Continuation, depth, target)
                    : null;
                stored ??= StoreProperty(operation, target, operation, next.Continuation, depth);
            }
            finally
            { _context.ReleaseOperand(operation); }
            return stored is { Classification.IsExact: true } done
                ? new(increment is { IsPostfix: true } ? old : computed, done.Continuation, FrontendSubsetClassification.Exact)
                : Approximate(operation, stored?.Continuation ?? next.Continuation,
                    stored?.Classification.Abstention ?? FrontendAbstention.UnsupportedOperationKind);
        }
        finally
        {
            if (held)
            { _context.ReleaseOperand(receiver!); }
            foreach (var argument in target.Arguments)
            { _context.ReleaseOperand(argument.Value); }
        }
    }

    internal TotalBodyValue? PinPropertyStoreTarget(IPropertyReferenceOperation target, IrBlockId block, bool readValue = false)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var receiver = target.Instance;
        var self = IsImplicitThis(receiver);
        if (!AllowOpaqueCalls && !readValue || receiver == null ||
            target.Property is not { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, SetMethod: not null } ||
            !readValue && target.Arguments.IsEmpty || !HasPlainArguments(target.Arguments) ||
            (self ? !_context.Target.ContainingType.IsReferenceType
                : receiver is IInstanceReferenceOperation || receiver.Type is not { IsReferenceType: true }))
        { return null; }
        if (!self)
        {
            var pinned = PinStoreReceiver(receiver, block);
            if (!pinned.Classification.IsExact)
            { return pinned; }
            block = pinned.Continuation;
        }
        if (PinIndexerArguments(target, target.Arguments, ref block, 0) is { } failure)
        { return failure; }
        return readValue ? LowerBodyValue(target, block, 1)
            : new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? StoreProperty(IOperation store, IPropertyReferenceOperation target, IOperation assigned,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (SourceSetter?.Invoke(store, target, assigned, block, depth) is { } inlined)
        { return inlined; }
        return target.Property.SetMethod is { } setter
            ? OpaqueCall(store, setter, target.Instance, target.Arguments, block, depth, assigned) : null;
    }

    private static bool IsLanguageOperator(IIncrementOrDecrementOperation? increment, ICompoundAssignmentOperation? compound)
    {
        return increment != null
            ? increment is { IsLifted: false, OperatorMethod: null }
            : compound is { IsLifted: false, OperatorMethod: null, InConversion.IsUserDefined: false, OutConversion.IsUserDefined: false };
    }
}
