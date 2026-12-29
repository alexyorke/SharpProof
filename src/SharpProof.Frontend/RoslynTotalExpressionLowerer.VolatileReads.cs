namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? VolatileFieldRead(IFieldReferenceOperation read, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var field = read.Field;
        var owner = field.ContainingType;
        if (!AllowOpaqueCalls || !IsValueUse(read) || !CSharpOperationSemantics.HasIndependentFieldStorage(field) ||
            !CSharpOperationSemantics.IsValueDomain(field.Type) ||
            !field.IsStatic && !owner.IsReferenceType)
        { return null; }
        if (field.IsStatic && owner.StaticConstructors.Length != 0 &&
            (ShadowCallSkeleton || TypeInitializationFree?.Invoke(owner) != true && !IsInitializedOwnType(owner) && !IsInitializedAtEntry(owner)))
        {
            if (ShadowCallSkeleton)
            { return null; }
            var initializer = UnknownStaticInitializer?.Invoke(owner);
            if (initializer == null && read == LeadingInitialization)
            {
                initializer = Calls?.TryTakeLeadingInitializer(owner);
                if (initializer != null)
                { _initializedAtEntry = owner; }
            }
            if (initializer == null)
            { return null; }
            block = EmitOpaqueCall(read, initializer, [], block, null, IrOpaqueCallEffects.All).Continuation;
        }
        if (!field.IsStatic && !IsImplicitThis(read.Instance))
        {
            var receiver = LowerBodyValue(read.Instance!, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(read, receiver.Continuation, receiver.Classification.Abstention); }
            block = CheckReceiver(read, receiver.Value, receiver.Continuation);
        }
        var display = CompilerIdentityBridge.CreateSymbolDisplay(field);
        var synchronization = _context.OpaqueCallSite(read, IrOpaqueCallEffects.Synchronizes, display);
        var member = _factory.GetOrCreateMember(CompilerIdentityBridge.InternSymbol(_factory, field), _context.Type(owner),
            IrOpaqueCallSite.MemberName("volatile:" + display), _factory.BooleanType, true, []);
        _builder!.CallSnapshot(block, synchronization, null, member, null, []);
        _builder.Havoc(block, synchronization, IrHavocKind.Memory, IrHavocOrigin.Approximation);
        var value = _context.Temporary(_context.Type(field.Type));
        _builder.Havoc(block, field.IsStatic ? _context.StaticReadSite(read) : _context.Site(read),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    internal bool CanLowerVolatileFieldWrite(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        if (!AllowOpaqueCalls || !IsSupportedVolatileFieldWrite(field))
        { return false; }
        var owner = field.ContainingType;
        return !field.IsStatic || owner.StaticConstructors.Length == 0 ||
            !ShadowCallSkeleton && (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner) ||
                Calls?.MayRunUnknownInitializer(owner) == true);
    }

    private static bool IsSupportedVolatileFieldWrite(IFieldSymbol field)
    {
        return field is { IsVolatile: true, IsReadOnly: false, IsConst: false } &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field) &&
            CSharpOperationSemantics.IsValueDomain(field.Type) &&
            (field.IsStatic
                ? !field.GetAttributes().Any(static attribute => attribute.AttributeClass is
                {
                    Name: "ThreadStaticAttribute",
                    ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                })
                : field.ContainingType.IsReferenceType);
    }

    private TotalBodyValue? VolatileFieldWrite(ISimpleAssignmentOperation assignment, IFieldReferenceOperation target,
        IrBlockId block, int depth, bool captured = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var field = target.Field;
        var owner = field.ContainingType;
        if (!AllowOpaqueCalls || !IsSupportedVolatileFieldWrite(field) ||
            Reject(assignment, depth) != FrontendAbstention.None)
        { return null; }
        IMethodSymbol? initializer = null;
        if (field.IsStatic && owner.StaticConstructors.Length != 0 &&
            (ShadowCallSkeleton || TypeInitializationFree?.Invoke(owner) != true && !IsInitializedOwnType(owner)))
        {
            if (ShadowCallSkeleton || UnknownStaticInitializer?.Invoke(owner) is not { } staticInitializer)
            { return null; }
            initializer = staticInitializer;
        }
        var implicitThis = IsImplicitThis(target.Instance);
        if (!field.IsStatic && !implicitThis && target.Instance == null)
        { return null; }
        IrTerm? receiver = null;
        if (!field.IsStatic && !implicitThis)
        {
            var lowered = LowerBodyValue(target.Instance!, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(assignment, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = Pin(target.Instance!, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        var storeBlock = right.Continuation;
        if (initializer != null)
        { storeBlock = EmitOpaqueCall(assignment, initializer, [], storeBlock, null, IrOpaqueCallEffects.All).Continuation; }
        var result = ApplyRule(assignment,
            CSharpOperationSemantics.FieldWrite(_factory, right.Value, receiver), storeBlock);
        storeBlock = result.Continuation;
        var display = CompilerIdentityBridge.CreateSymbolDisplay(field);
        var synchronization = _context.OpaqueCallSite(assignment, IrOpaqueCallEffects.Synchronizes, display);
        var member = _factory.GetOrCreateMember(CompilerIdentityBridge.InternSymbol(_factory, field), _context.Type(owner),
            IrOpaqueCallSite.MemberName("volatile:" + display), _factory.BooleanType, true, []);
        _builder!.CallSnapshot(storeBlock, synchronization, null, member, null, []);
        _builder.Havoc(storeBlock, synchronization, IrHavocKind.Memory, IrHavocOrigin.Approximation);
        var writeSite = ReceiverWriteSite(assignment, target.Instance);
        if (field.IsStatic)
        { _builder.Write(storeBlock, writeSite, IrWriteRegion.Static); }
        else
        { WriteFieldEffect(storeBlock, writeSite, receiver ?? (captured ? null : ImplicitReceiver(target.Instance))); }
        return result;
    }
}
