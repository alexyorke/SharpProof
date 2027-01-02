namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal bool CanLowerVolatileFieldWrite(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        if (!AllowOpaqueCalls || !field.IsVolatile || !CSharpOperationSemantics.HasIndependentFieldStorage(field) ||
            !CSharpOperationSemantics.IsValueDomain(field.Type) || field.IsReadOnly || field.IsConst)
        { return false; }
        var owner = field.ContainingType;
        return !field.IsStatic || owner.StaticConstructors.Length == 0 ||
            !ShadowCallSkeleton && (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner) ||
                Calls?.MayRunUnknownInitializer(owner) == true ||
                Calls?.HasNoNestedFieldInitialization(owner) == true);
    }

    private TotalBodyValue? VolatileFieldAccess(IMemberReferenceOperation access, IFieldSymbol field,
        IrBlockId block, int depth, ISimpleAssignmentOperation? assignment = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || !field.IsVolatile || !CSharpOperationSemantics.HasIndependentFieldStorage(field) ||
            !CSharpOperationSemantics.IsValueDomain(field.Type) ||
            (assignment == null ? !IsValueUse(access) :
            field.IsReadOnly || field.IsConst || Reject(assignment, depth) != FrontendAbstention.None))
        { return null; }

        var owner = field.ContainingType;
        IMethodSymbol? initializer = null;
        if (field.IsStatic && owner.StaticConstructors.Length != 0 &&
            (ShadowCallSkeleton || !FieldInitializationFree(access, owner) && !IsInitializedOwnType(owner) &&
                (assignment != null || !IsInitializedAtEntry(owner))))
        {
            if (ShadowCallSkeleton)
            { return null; }
            initializer = TakeUnknownOrLeadingInitializer(owner, assignment == null ? access : null, includeGuarded: false);
            if (initializer == null)
            { return null; }
        }

        var operation = (IOperation?)assignment ?? access;
        IrTerm? receiver = null;
        if (!field.IsStatic && !IsImplicitThis(access.Instance))
        {
            if (access.Instance == null)
            { return null; }
            var lowered = LowerBodyValue(access.Instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            receiver = assignment == null ? lowered.Value : Pin(access.Instance, lowered.Value, block);
        }

        // A store evaluates its right side before the field access can fault.
        TotalBodyValue write = default;
        if (assignment != null)
        {
            write = LowerBodyValue(assignment.Value, block, depth + 1);
            if (!write.Classification.IsExact)
            { return write; }
            block = write.Continuation;
        }
        if (initializer != null)
        { block = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All).Continuation; }
        if (assignment != null)
        {
            // A value-type receiver cannot be null; its own evaluation already
            // faulted on any enclosing reference dereference.
            if (receiver == null || field.ContainingType.IsReferenceType)
            {
                write = ApplyRule(assignment, CSharpOperationSemantics.FieldWrite(_factory, write.Value, receiver), block);
                block = write.Continuation;
            }
        }
        else if (receiver != null && field.ContainingType.IsReferenceType)
        { block = CheckReceiver(access, receiver, block); }

        var display = CompilerIdentityBridge.CreateSymbolDisplay(field);
        var synchronization = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Synchronizes, display);
        var member = _factory.GetOrCreateMember(CompilerIdentityBridge.InternSymbol(_factory, field), _context.Type(owner),
            IrOpaqueCallSite.MemberName("volatile:" + display), _factory.BooleanType, true, []);
        _builder!.CallSnapshot(block, synchronization, null, member, null, []);
        _builder.Havoc(block, synchronization, IrHavocKind.Memory, IrHavocOrigin.Approximation);

        if (assignment == null)
        {
            var value = _context.Temporary(_context.Type(field.Type));
            _builder.Havoc(block, field.IsStatic ? _context.StaticReadSite(access) : _context.Site(access),
                IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
            return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
        }
        var writeSite = ReceiverWriteSite(assignment, access.Instance);
        if (field.IsStatic)
        { _builder.Write(block, writeSite, IrWriteRegion.Static); }
        else
        {
            WriteFieldEffect(block, writeSite, receiver ??
                (assignment.Target is IFieldReferenceOperation ? ImplicitReceiver(access.Instance) : null));
        }
        return write;
    }
}
