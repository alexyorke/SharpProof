namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // `E` as a value, which C# allows only for a field-like event inside its
    // declaring type: a read of the delegate field the compiler adds. Any code
    // may have subscribed or unsubscribed since, so what the read yields is an
    // unconstrained reference, null included, and two reads are not related. A
    // null receiver faults, as for a field. Only a read is admitted: an
    // assignment or a reference to the event could change what it holds. A
    // static read follows the rule for a static field of its type.
    private TotalBodyValue? FieldLikeEventRead(IEventReferenceOperation read, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var @event = read.Event;
        var owner = @event.ContainingType;
        if (!AllowOpaqueCalls || !IsValueUse(read) || !@event.IsStatic && owner.TypeKind != TypeKind.Class)
        { return null; }
        if (@event.IsStatic && !MayUseStaticEvent(owner))
        {
            if (ShadowCallSkeleton || UnknownStaticInitializer?.Invoke(owner) is not { } initializer)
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

    // `x.E += h` and `x.E -= h` call the event's add or remove accessor with
    // the handler, as an unknown call: the receiver, then the handler, then the
    // null check. A field-like accessor replaces the hidden delegate field and
    // may throw and allocate; any other accessor runs arbitrary code. A
    // non-dispatched source accessor needs a checked absence of preconditions
    // before an opaque call can stand in for its body.
    private TotalBodyValue? EventSubscription(IEventAssignmentOperation assignment, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var reference = (IEventReferenceOperation)assignment.EventReference;
        var @event = reference.Event;
        var accessor = (assignment.Adds ? @event.AddMethod : @event.RemoveMethod)!;
        var sourceAccessor = !@event.DeclaringSyntaxReferences.IsEmpty &&
            RoslynVersionCompatibility.PartialImplementationPart(@event) == null &&
            (accessor.IsImplicitlyDeclared ||
                !@event.IsStatic && @event.ContainingType.TypeKind == TypeKind.Class &&
                accessor is { IsVirtual: false, IsOverride: false, IsAbstract: false, IsExtern: false, DeclaringSyntaxReferences.Length: 1 } &&
                TypeInitializationFree?.Invoke(@event.ContainingType) == true &&
                HasNoPreconditions?.Invoke(accessor, _context) == true);
        if (@event.IsStatic && !@event.DeclaringSyntaxReferences.IsEmpty && !MayUseStaticEvent(@event.ContainingType) &&
            (ShadowCallSkeleton || UnknownStaticInitializer?.Invoke(@event.ContainingType) == null))
        { return null; }
        return OpaqueCall(assignment, accessor, reference.Instance, [], block, depth, assignment.HandlerValue,
            sourceAccessor: sourceAccessor);
    }

    // Using a static event of a source type may run its initializer.
    private bool MayUseStaticEvent(INamedTypeSymbol owner)
    {
        return owner.StaticConstructors.Length == 0 || !ShadowCallSkeleton &&
            (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner));
    }
}
