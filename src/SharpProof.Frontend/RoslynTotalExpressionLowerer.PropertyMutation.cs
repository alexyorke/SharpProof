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
        // One admission predicate for the backing-field fast path: only a
        // compound assignment to an instance auto-property whose backing
        // write is supported takes it (below). Increments and unsupported
        // writes keep their field-mutation dispatch, static auto-properties
        // keep theirs, and everything else stores through the setter on
        // the explicit path.
        var useBacking = backing != null && compound != null && !property.IsStatic &&
            CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(backing), _context.Target.ContainingAssembly, simpleAssignment: true);
        if (backing != null && !useBacking)
        { return null; }
        var userOperatorMethod = compound is { OperatorMethod: { } operatorMethod }
            ? operatorMethod : null;
        var delegateUpdate = compound != null && !property.IsIndexer && IsDelegateUpdate(compound);
        // Lifted nullable compound (pinned Roslyn 4.14 ICompoundAssignmentOperation:
        // IsLifted with no OperatorMethod, identity In/Out conversions): the same
        // admission the local/parameter lifted-store arm uses, applied to the
        // property place so the setter (or backing store) receives the
        // materialized nullable instead of abstaining at the scalar gate below.
        var liftedTarget = CSharpOperationSemantics.ModeledNullableUnderlying(property.Type);
        var liftedValue = compound == null ? null :
            CSharpOperationSemantics.ModeledNullableUnderlying(compound.Value.Type) ??
            (liftedTarget != null && SymbolEqualityComparer.Default.Equals(compound.Value.Type, liftedTarget)
                ? liftedTarget : null);
        var liftedCompound = compound is { IsLifted: true, OperatorMethod: null } liftedAssignment &&
            liftedTarget != null && liftedValue != null &&
            (!liftedAssignment.InConversion.Exists || liftedAssignment.InConversion.IsIdentity) &&
            (!liftedAssignment.OutConversion.Exists || liftedAssignment.OutConversion.IsIdentity) &&
            LiftedShape(liftedAssignment.OperatorKind, liftedTarget, liftedValue, liftedTarget) != LiftedKind.None;
        var appends = AdmitStringAppend(operation);
        var lifted = increment != null && IsLiftedIncrement(increment);
        if (!HasPlainArguments(target.Arguments))
        { return null; }
        // The remaining gate is the language-scalar arm: every special
        // branch above (string append, lifted increment or compound, user
        // operator, delegate update) bypasses it, and on that arm the operator
        // must be a plain language operator producing an integer/boolean
        // scalar. Guard order and short-circuiting are unchanged from the
        // combined condition this replaces.
        if (!appends && !lifted && !liftedCompound && userOperatorMethod == null && !delegateUpdate && (!IsLanguageOperator(increment, compound) ||
                !CSharpOperationSemantics.IsScalar(property.Type) ||
                _factory.GetTypeInfo(_context.Type(property.Type)).Kind is not (IrTypeKind.Integer or IrTypeKind.Boolean)))
        { return null; }
        if (RootBody?.Invoke() == false)
        { return null; }
        var receiver = target.Instance;
        if (!TryPinPropertyReceiver(target, captured == null, ref block, out var held, out var pinFailure))
        { return null; }
        try
        {
            if (pinFailure != null)
            { return Approximate(operation, pinFailure.Value.Continuation, pinFailure.Value.Classification.Abstention); }
            if (captured == null && PinIndexerArguments(operation, target.Arguments, ref block, depth) is { } failed)
            { return failed; }
            // A branching RHS has already evaluated the receiver, arguments and getter.
            var read = captured == null ? LowerBodyValue(target, block, depth + 1)
                : new TotalBodyValue(_factory.Variable(_context.Capture(captured.Id, target.Type)), block, FrontendSubsetClassification.Exact);
            if (!read.Classification.IsExact)
            { return Approximate(operation, read.Continuation, read.Classification.Abstention); }
            var old = Pin(target, read.Value, read.Continuation);
            TotalBodyValue next;
            // The gate vars above are the single source for branch selection:
            // the gate only lets a lifted increment through when `lifted`
            // holds, and only lets an indexer user-operator compound through
            // when it does not hold, so dispatch need not re-derive either.
            if (lifted)
            { next = LiftedMemberIncrement(increment!, old, read.Continuation); }
            else if (increment != null)
            {
                var rule = IncrementRule(increment, old, read.Continuation);
                next = ApplyClassifiedRule(operation, rule, read.Continuation);
            }
            else if (appends)
            { next = AppendString(compound!, old, read.Continuation, depth); }
            else if (userOperatorMethod is { } method)
            {
                // The getter ran before the RHS. Give the operator that value
                // even if the RHS replaces the receiver or writes the property.
                var compoundUpdate = compound!;
                _context.PinOperand(compoundUpdate.Target, old);
                try
                {
                    next = UserCompound(compoundUpdate, method, read.Continuation, depth) ??
                        Approximate(operation, read.Continuation, FrontendAbstention.UnsupportedMutation);
                }
                finally
                { _context.ReleaseOperand(compoundUpdate.Target); }
            }
            else
            {
                var right = LowerBodyValue(compound!.Value, read.Continuation, depth + 1);
                if (!right.Classification.IsExact)
                { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
                if (liftedCompound)
                {
                    // Mirror LiftedMemberIncrement: decompose the getter value
                    // and (when nullable-typed) the right operand, combine with
                    // the shared lifted rule, and materialize null when any
                    // lifted operand is null (pinned runtime lifted semantics
                    // for Nullable<T> operators, Roslyn 4.14 IsLifted compound).
                    var rightParts = CSharpOperationSemantics.ModeledNullableUnderlying(compound!.Value.Type) != null
                        ? ReferenceParts(compound.Value.Type!, right.Value)
                        : new NullableParts(_factory.Boolean(true), right.Value);
                    var (hasValue, liftedRule) = LiftedValue(compound!.OperatorKind, compound.IsChecked,
                        ReferenceParts(property.Type, old), rightParts);
                    next = liftedRule.Classification.IsExact
                        ? MaterializeNullable(compound, property.Type, hasValue,
                            present => ApplyRule(compound, liftedRule, present), right.Continuation)
                        : Approximate(compound, right.Continuation, liftedRule.Classification.Abstention);
                }
                else
                {
                    next = delegateUpdate
                        ? ApplyDelegateUpdate(compound, old, right)
                        : ApplyClassifiedRule(operation, CompoundRule(compound, old, right.Value, right.Continuation), right.Continuation);
                }
            }
            if (!next.Classification.IsExact)
            { return next; }
            var computed = Pin(operation, next.Value, next.Continuation);
            if (useBacking)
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
                // Reaching here, the operation is an increment or a compound
                // assignment: the access above was derived from one's target
                // (or its capture), so no null re-check is needed.
                stored = property.IsIndexer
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

    // Shared receiver discipline for property read-modify-write and captured
    // property stores, for instance and static properties alike: a static
    // property has no receiver to pin, an implicit `this` receiver needs a
    // reference-type target, and any other receiver must be a reference-type
    // place whose value is pinned before the getter or right-hand side can
    // replace it. Returns false when the receiver shape is not admissible;
    // a failed pin is reported through `failure` for the caller to abstain
    // with its own operation. `held` follows the pin attempt so callers can
    // release the pinned operand exactly as before.
    private bool TryPinPropertyReceiver(IPropertyReferenceOperation target, bool pin, ref IrBlockId block,
        out bool held, out TotalBodyValue? failure)
    {
        held = false;
        failure = null;
        var receiver = target.Instance;
        if (target.Property.IsStatic)
        {
            return receiver == null;
        }
        if (IsImplicitThis(receiver))
        {
            return _context.Target.ContainingType.IsReferenceType;
        }
        if (receiver is null or IInstanceReferenceOperation || receiver.Type is not { IsReferenceType: true })
        {
            return false;
        }
        held = true;
        if (!pin)
        {
            return true;
        }
        var pinned = PinStoreReceiver(receiver, block);
        if (!pinned.Classification.IsExact)
        {
            failure = pinned;
            return true;
        }
        block = pinned.Continuation;
        return true;
    }

    internal TotalBodyValue? PinPropertyStoreTarget(IPropertyReferenceOperation target, IrBlockId block, bool readValue = false)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls && !readValue ||
            target.Property is not { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, SetMethod: not null } ||
            !readValue && target.Arguments.IsEmpty || !HasPlainArguments(target.Arguments))
        { return null; }
        if (!TryPinPropertyReceiver(target, pin: true, ref block, out _, out var pinFailure))
        { return null; }
        if (pinFailure != null)
        { return pinFailure; }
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

    // Pinned Roslyn 4.14 (Directory.Packages.props RoslynVersion): the
    // unary operation behind increments exposes IsLifted/OperatorMethod
    // but no In/OutConversion properties -- those exist only on the
    // binary operation behind compounds -- so the conversion conjuncts
    // below are API-driven, not an accidental asymmetry. The shared
    // unlifted/no-user-operator core is single-sourced in IsPlainOperator;
    // evaluation order (lifted, operator method, then conversions) is
    // unchanged.
    private static bool IsLanguageOperator(IIncrementOrDecrementOperation? increment, ICompoundAssignmentOperation? compound)
    {
        return increment != null
            ? IsPlainOperator(increment.IsLifted, increment.OperatorMethod)
            : compound is { } assignment && IsPlainOperator(assignment.IsLifted, assignment.OperatorMethod) &&
                !assignment.InConversion.IsUserDefined && !assignment.OutConversion.IsUserDefined;
    }

    private static bool IsPlainOperator(bool isLifted, IMethodSymbol? operatorMethod)
    { return !isLifted && operatorMethod == null; }
}
