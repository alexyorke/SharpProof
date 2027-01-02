namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private TotalBodyValue? TryRefFieldConstructorChain(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var constructor = invocation.TargetMethod;
        if (!invocation.Arguments.Any(static argument => argument.Parameter is { RefKind: RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter }) ||
            _calls?.HasNoPreconditions(_context, constructor) != true)
        { return null; }

        // A chained constructor call passes by-ref arguments as locations, not
        // loaded pointees, so a null managed reference is never dereferenced.
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { RefKind: not RefKind.Out } parameter)
            { return null; }
            var value = parameter.RefKind == RefKind.None
                ? _expressions.LowerBodyValue(argument.Value, block, depth + 1)
                : _expressions.LowerReferenceAddress(argument.Value, block, parameter.RefKind.IsReadOnlyParameter(), depth + 1);
            if (!value.Classification.IsExact)
            { return value; }
            block = value.Continuation;
        }
        return _expressions.EmitOpaqueCall(invocation, constructor, [], block, null, IrOpaqueCallEffects.All);
    }
}
