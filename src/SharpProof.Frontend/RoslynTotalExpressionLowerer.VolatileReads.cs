namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // A read of a volatile field synchronizes with other threads (C# 14.5.4).
    // The receiver is evaluated and checked for null as for any field. The
    // read then runs as a synchronization site, after which no earlier heap
    // fact is known, and yields an unconstrained value: it is never cached or
    // related to an earlier read or store. A static read follows the type
    // initialization rule of a static field. Only a claim body admits it, and
    // only as a value: a store, an increment or a reference stays refused.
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
            (ShadowCallSkeleton || TypeInitializationFree?.Invoke(owner) != true && !IsInitializedOwnType(owner)))
        {
            if (ShadowCallSkeleton || UnknownStaticInitializer?.Invoke(owner) is not { } initializer)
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
        // Another thread's writes may be visible from here on.
        _builder.Havoc(block, synchronization, IrHavocKind.Memory, IrHavocOrigin.Approximation);
        var value = _context.Temporary(_context.Type(field.Type));
        _builder.Havoc(block, field.IsStatic ? _context.StaticReadSite(read) : _context.Site(read),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }
}
