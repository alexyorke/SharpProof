namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private TotalBodyValue? TryRefFieldConstructorChain(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var constructor = invocation.TargetMethod;
        if (constructor.ContainingType is not { IsRefLikeType: true, IsReadOnly: true } owner ||
            !owner.GetMembers().OfType<IFieldSymbol>().Any(static field => field.RefKind != RefKind.None) ||
            invocation.Arguments.Length != constructor.Parameters.Length ||
            !invocation.Arguments.Any(argument => argument.Value is IInvocationOperation call &&
                _expressions.IsUnsafeNullRef(call.TargetMethod)) ||
            _calls?.HasNoPreconditions(_context, constructor) != true)
        { return null; }

        // The chain passes locations to the other constructor. A null ref is
        // a location too, and must never be evaluated as a value argument.
        foreach (var argument in invocation.Arguments)
        {
            if (argument is not { ArgumentKind: ArgumentKind.Explicit, Parameter: { } parameter } ||
                !SymbolEqualityComparer.Default.Equals(parameter.Type, argument.Value.Type))
            { return null; }
            if (argument.Value is IParameterReferenceOperation { Parameter: { } source } && _context.OwnsParameter(source) &&
                (parameter.RefKind == RefKind.None && source.RefKind == RefKind.None ||
                    (parameter.RefKind == RefKind.Ref || parameter.RefKind.IsReadOnlyParameter()) && parameter.RefKind == source.RefKind &&
                    source.ScopedKind == ScopedKind.None && parameter.ScopedKind == ScopedKind.None))
            { continue; }
            if (parameter is not { RefKind: RefKind.Ref, ScopedKind: ScopedKind.None } ||
                argument.Value is not IInvocationOperation call || !_expressions.IsUnsafeNullRef(call.TargetMethod))
            { return null; }
        }

        foreach (var argument in invocation.Arguments)
        {
            var value = argument.Parameter!.RefKind == RefKind.None
                ? _expressions.LowerBodyValue(argument.Value, block, depth + 1)
                : _expressions.LowerReferenceAddress(argument.Value, block, argument.Parameter.RefKind.IsReadOnlyParameter(), depth + 1);
            if (!value.Classification.IsExact)
            { return value; }
            block = value.Continuation;
        }
        return _expressions.EmitOpaqueCall(invocation, constructor, [], block, null, IrOpaqueCallEffects.All);
    }
}
