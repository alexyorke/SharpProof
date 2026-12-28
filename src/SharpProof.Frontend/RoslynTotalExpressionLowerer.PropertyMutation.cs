namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // `p += x`, `p -= x`, `p++` and `--p` where `p` is a property with no
    // arguments whose accessors have bodies, are virtual or come from metadata.
    // C# evaluates the receiver once, calls the getter, evaluates `x`, applies
    // the operator, and calls the setter with the result. The receiver is held
    // where it was evaluated, so `x` cannot change which object the setter
    // runs on, and a null receiver faults at the getter, before `x` runs. The
    // value read is held too, so `x` cannot change what the operator reads.
    // The result of `p++` is the value read; the others give the value stored.
    // Only a property of `this` in a class, or of a value of a reference type,
    // is admitted: a struct receiver is a place, and holding its value would
    // store into a copy. A property whose setter is compiler-implemented is
    // left to the backing-field paths, which model it. The operator itself
    // must be the language's own, on integers, booleans or admitted nullable increments, as it is for a
    // field. Only the body being verified is admitted: a callee that holds one
    // stays an unknown call, as it was, so expanding it cannot spend work that
    // a later call needs.
    private TotalBodyValue? PropertyMutation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var increment = operation as IIncrementOrDecrementOperation;
        var compound = operation as ICompoundAssignmentOperation;
        if ((increment?.Target ?? compound?.Target) is not IPropertyReferenceOperation
            {
                Property: { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, GetMethod: not null, SetMethod: not null } property
            } target ||
            CSharpOperationSemantics.SetterField(property) != null)
        { return null; }
        // A string `+=` also takes an indexer.
        var appends = compound != null && CSharpOperationSemantics.IsStringAppend(compound);
        var lifted = increment != null && IsLiftedIncrement(increment);
        if (appends
            ? !HasPlainArguments(target.Arguments)
            : !target.Arguments.IsEmpty || !lifted && (!IsLanguageOperator(increment, compound) ||
                !CSharpOperationSemantics.IsScalar(property.Type) ||
                _factory.GetTypeInfo(_context.Type(property.Type)).Kind is not (IrTypeKind.Integer or IrTypeKind.Boolean)))
        { return null; }
        var receiver = target.Instance;
        var held = false;
        if (IsImplicitThis(receiver))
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
            if (held)
            {
                var pinned = PinStoreReceiver(receiver!, block);
                if (!pinned.Classification.IsExact)
                { return Approximate(operation, pinned.Continuation, pinned.Classification.Abstention); }
                block = pinned.Continuation;
            }
            if (PinIndexerArguments(operation, target.Arguments, ref block, depth) is { } failed)
            { return failed; }
            var read = LowerBodyValue(target, block, depth + 1);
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
            else
            {
                var right = LowerBodyValue(compound!.Value, read.Continuation, depth + 1);
                if (!right.Classification.IsExact)
                { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
                var rule = CompoundRule(compound, old, right.Value, right.Continuation);
                next = ApplyClassifiedRule(operation, rule, right.Continuation);
            }
            if (!next.Classification.IsExact)
            { return next; }
            // The setter takes the computed value as the operation's own.
            var computed = Pin(operation, next.Value, next.Continuation);
            _context.PinOperand(operation, computed);
            TotalBodyValue? stored;
            try
            { stored = StoreProperty(operation, target, operation, next.Continuation, depth); }
            finally
            { _context.ReleaseOperand(operation); }
            return stored is { Classification.IsExact: true } done
                ? new(increment is { IsPostfix: true } ? old : computed, done.Continuation, FrontendSubsetClassification.Exact)
                : Approximate(operation, stored?.Continuation ?? next.Continuation,
                    stored?.Classification.Abstention ?? FrontendAbstention.UnsupportedOperationKind);
        }
        finally
        {
            // A body lowers more than once over the same operations.
            if (held)
            { _context.ReleaseOperand(receiver!); }
            foreach (var argument in target.Arguments)
            { _context.ReleaseOperand(argument.Value); }
        }
    }

    // `map[key] = value` whose value branches: C# evaluates the receiver and
    // the indices before the value, so both are held here, and the setter runs
    // on them after the branches. A struct receiver is a place, and holding its
    // value would store into a copy. Null when the indexer is not admitted.
    internal TotalBodyValue? PinIndexerStoreTarget(IPropertyReferenceOperation target, IrBlockId block)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var receiver = target.Instance;
        var self = IsImplicitThis(receiver);
        if (!AllowOpaqueCalls || receiver == null ||
            target.Property is not { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, SetMethod: not null } ||
            target.Arguments.IsEmpty || !HasPlainArguments(target.Arguments) ||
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
        return PinIndexerArguments(target, target.Arguments, ref block, 0) ??
            new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact);
    }

    // The setter of `target`, run with `assigned` as its value: its body when
    // the source has one, else an unknown call. A setter the compiler
    // implements is not run, since it only stores the backing field.
    private TotalBodyValue? StoreProperty(IOperation store, IPropertyReferenceOperation target, IOperation assigned,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (SourceSetter?.Invoke(store, target, assigned, block, depth) is { } inlined)
        { return inlined; }
        return target.Property.SetMethod is { } setter
            ? OpaqueCall(store, setter, target.Instance, target.Arguments, block, depth, assigned) : null;
    }

    // The language's own `++`, `--` and compound operators, not a lifted one
    // nor one a type declares.
    private static bool IsLanguageOperator(IIncrementOrDecrementOperation? increment, ICompoundAssignmentOperation? compound)
    {
        return increment != null
            ? increment is { IsLifted: false, OperatorMethod: null }
            : compound is { IsLifted: false, OperatorMethod: null, InConversion.IsUserDefined: false, OutConversion.IsUserDefined: false };
    }
}
