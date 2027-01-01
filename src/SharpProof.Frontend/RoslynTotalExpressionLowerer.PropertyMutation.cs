namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? PropertyMutation(IOperation operation, IOperation place, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var increment = operation as IIncrementOrDecrementOperation;
        var compound = operation as ICompoundAssignmentOperation;
        var captured = place as IFlowCaptureReferenceOperation;
        var access = captured == null ? place : _context.CapturedProperty(captured);
        if (access is not IPropertyReferenceOperation
            {
                Property: { ReturnsByRef: false, ReturnsByRefReadonly: false, GetMethod: not null, SetMethod: not null } property
            } target)
        { return null; }
        var backing = CSharpOperationSemantics.SetterField(property);
        var useBacking = backing != null && compound != null && !property.IsStatic &&
            CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(backing), _context.Target.ContainingAssembly);
        if (backing != null && !useBacking)
        { return null; }
        var delegateUpdate = compound != null && IsDelegateUpdate(compound);
        if (!HasPlainArguments(target.Arguments) || property.IsIndexer && delegateUpdate ||
            IsLanguageOperator(increment, compound) && !AdmitStringAppend(operation) && !delegateUpdate &&
                !CSharpOperationSemantics.IsScalar(property.Type))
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
            var original = captured == null ? null : _context.CapturedPlace(captured).Original;
            if (captured != null && original == null)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedMutation); }
            var read = original == null ? LowerBodyValue(target, block, depth + 1)
                : new TotalBodyValue(original, block, FrontendSubsetClassification.Exact);
            if (!read.Classification.IsExact)
            { return Approximate(operation, read.Continuation, read.Classification.Abstention); }
            var old = Pin(target, read.Value, read.Continuation);
            var next = UpdateValue(operation, old, read.Continuation, depth);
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
                ? MutationResult(operation, old, computed, done.Continuation)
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

    private TotalBodyValue UpdateValue(IOperation operation, IrTerm old, IrBlockId block, int depth)
    {
        if (operation is IIncrementOrDecrementOperation increment)
        { return ApplyIncrementUpdate(increment, old, block); }
        var compound = (ICompoundAssignmentOperation)operation;
        var target = _context.ResolvedCapturedStore(compound.Target) ?? compound.Target;
        if (RefLocalOf(compound.Target) is { } local && RefTarget(local) is { } bound)
        { target = bound; }
        var member = target is IFieldReferenceOperation or
            IPropertyReferenceOperation { Property: { ReturnsByRef: false, ReturnsByRefReadonly: false } };
        var slot = target is ILocalReferenceOperation or IParameterReferenceOperation ||
            target is IFlowCaptureReferenceOperation capture && _context.StorageCaptureSymbol(capture.Id) != null;
        if (AdmitStringAppend(compound) && (slot || member || target is IArrayElementReferenceOperation or
            IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { ReturnsByRef: false, ReturnsByRefReadonly: false } }))
        { return AppendString(compound, old, block, depth); }
        if ((slot || member) && compound.OperatorMethod is { } method)
        {
            // The call lowerer consumes the already evaluated target as its first argument.
            _context.PinOperand(compound.Target, old);
            try
            {
                return UserCompound(compound, method, block, depth) ??
                    Approximate(operation, block, FrontendAbstention.UnsupportedMutation);
            }
            finally
            { _context.ReleaseOperand(compound.Target); }
        }
        var right = LowerBodyValue(compound.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
        return IsDelegateUpdate(compound) && (member || IsLocalDelegateUpdate(compound))
            ? ApplyDelegateUpdate(compound, old, right)
            : ApplyCompoundUpdate(compound, old, right);
    }

    private TotalBodyValue ApplyIncrementUpdate(IIncrementOrDecrementOperation increment, IrTerm old, IrBlockId block)
    {
        if (increment is not { IsLifted: true, OperatorMethod: null } ||
            CSharpOperationSemantics.ModeledNullableUnderlying(increment.Target.Type) is not { } stepped ||
            !CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(stepped), out _))
        { return ApplyClassifiedRule(increment, IncrementRule(increment, old, block), block); }
        var parts = ReferenceParts(increment.Target.Type!, old);
        var rule = CSharpOperationSemantics.IntegerArithmetic(_factory,
            increment.Kind == OperationKind.Increment ? IrBinaryOperator.Add : IrBinaryOperator.Subtract,
            parts.Value, _factory.Integer(parts.Value.Type, 1L), increment.IsChecked);
        return MaterializeNullable(increment, increment.Target.Type!, parts.HasValue, present => ApplyRule(increment, rule, present), block);
    }

    private TotalBodyValue ApplyCompoundUpdate(ICompoundAssignmentOperation compound, IrTerm old, TotalBodyValue right)
    {
        if (compound is { IsLifted: true, OperatorMethod: null } &&
            (!compound.InConversion.Exists || compound.InConversion.IsIdentity) &&
            (!compound.OutConversion.Exists || compound.OutConversion.IsIdentity) &&
            CSharpOperationSemantics.ModeledNullableUnderlying(compound.Target.Type) is { } targetType)
        {
            var valueType = CSharpOperationSemantics.ModeledNullableUnderlying(compound.Value.Type);
            var operandType = valueType ?? compound.Value.Type;
            if (operandType == null || valueType == null && !SymbolEqualityComparer.Default.Equals(operandType, targetType) ||
                !IsLiftedScalar(compound.OperatorKind, targetType, operandType, targetType))
            { return Approximate(compound, right.Continuation, FrontendAbstention.UnsupportedMutation); }
            var rightParts = valueType == null
                ? new NullableParts(_factory.Boolean(true), right.Value)
                : ReferenceParts(compound.Value.Type!, right.Value);
            var (hasValue, rule) = LiftedValue(compound.OperatorKind, compound.IsChecked,
                ReferenceParts(compound.Target.Type!, old), rightParts);
            return rule.Classification.IsExact
                ? MaterializeNullable(compound, compound.Target.Type!, hasValue,
                    present => ApplyRule(compound, rule, present), right.Continuation)
                : Approximate(compound, right.Continuation, rule.Classification.Abstention);
        }
        return ApplyClassifiedRule(compound, CompoundRule(compound, old, right.Value, right.Continuation), right.Continuation);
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

    internal TotalBodyValue? PinPropertyStoreTarget(IPropertyReferenceOperation target, IrBlockId block, CoreKind use)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (use == CoreKind.Store && (!AllowOpaqueCalls || target.Arguments.IsEmpty) ||
            target.Property is not { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, SetMethod: not null } ||
            !HasPlainArguments(target.Arguments))
        { return null; }
        if (!TryPinPropertyReceiver(target, pin: true, ref block, out _, out var pinFailure))
        { return null; }
        if (pinFailure != null)
        { return pinFailure; }
        if (PinIndexerArguments(target, target.Arguments, ref block, 0) is { } failure)
        { return failure; }
        return new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact);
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
