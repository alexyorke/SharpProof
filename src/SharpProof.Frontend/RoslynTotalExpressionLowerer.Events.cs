namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? FieldLikeEventRead(IEventReferenceOperation read, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var @event = read.Event;
        var owner = @event.ContainingType;
        if (!AllowOpaqueCalls || !IsValueUse(read) || !@event.IsStatic && owner.TypeKind != TypeKind.Class)
        { return null; }
        if (@event.IsStatic && !MayUseStaticEvent(owner))
        {
            if (ShadowCallSkeleton)
            { return null; }
            var initializer = TakeUnknownOrLeadingInitializer(owner, null, includeGuarded: false);
            if (initializer == null)
            { return null; }
            block = EmitOpaqueCall(read, initializer, [], block, null, IrOpaqueCallEffects.All).Continuation;
        }
        IrTerm? receiver = null;
        if (read.Instance != null && !IsImplicitThis(read.Instance))
        {
            var lowered = LowerBodyValue(read.Instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(read, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = lowered.Value;
            block = lowered.Continuation;
        }
        var value = _context.Temporary(_context.Type(read.Type));
        _builder!.Havoc(block, @event.IsStatic ? _context.StaticReadSite(read) : _context.StateReadSite(read),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return ApplyRule(read, CSharpOperationSemantics.FieldRead(_factory, _factory.Variable(value), receiver), block);
    }

    private TotalBodyValue? EventSubscription(IEventAssignmentOperation assignment, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var reference = (IEventReferenceOperation)assignment.EventReference;
        var @event = reference.Event;
        var accessor = (assignment.Adds ? @event.AddMethod : @event.RemoveMethod)!;
        var sourceAccessor = !@event.DeclaringSyntaxReferences.IsEmpty &&
            @event.PartialImplementationPart == null &&
            (accessor.IsImplicitlyDeclared ||
                !@event.IsStatic && @event.ContainingType.TypeKind == TypeKind.Class &&
                accessor is { IsVirtual: false, IsOverride: false, IsAbstract: false, IsExtern: false, DeclaringSyntaxReferences.Length: 1 } &&
                TypeInitializationFree?.Invoke(@event.ContainingType) == true &&
                HasNoPreconditions?.Invoke(accessor, _context) == true);
        if (@event.IsStatic && !@event.DeclaringSyntaxReferences.IsEmpty && !MayUseStaticEvent(@event.ContainingType) &&
            (ShadowCallSkeleton || TakeUnknownOrLeadingInitializer(@event.ContainingType, null, includeGuarded: false) == null))
        { return null; }
        return OpaqueCall(assignment, accessor, reference.Instance, [], block, depth, assignment.HandlerValue,
            sourceAccessor: sourceAccessor);
    }

    private bool MayUseStaticEvent(INamedTypeSymbol owner)
    {
        return owner.StaticConstructors.Length == 0 || !ShadowCallSkeleton &&
            (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner));
    }
}
