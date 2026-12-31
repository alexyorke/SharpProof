namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerFunctionPointerInvocation(
        IFunctionPointerInvocationOperation invocation, IrBlockId block, int depth)
    {
        // Any function-pointer signature whose result is void or an admitted
        // non-ref-like call type dispatches as an unknown call with all
        // effects (the callee address is opaque, and managed/unmanaged
        // conventions only govern the native transfer). Ref-returning
        // signatures stay refused: a by-ref result aliases callee storage
        // that the havoc result cannot represent.
        if ((invocation.Type == null || invocation.Type.SpecialType != SpecialType.System_Void) &&
            (invocation.Type == null || invocation.Type.IsRefLikeType || !IsAdmittedCallType(invocation.Type)) ||
            (invocation.Target?.Type as IFunctionPointerTypeSymbol)?.Signature is not { } signature ||
            signature.ReturnsByRef ||
            invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax ||
            syntax.ArgumentList.Arguments.Count != invocation.Arguments.Length ||
            invocation.Arguments.Length != signature.Parameters.Length ||
            signature.Parameters.Any(parameter =>
                parameter.Type.IsRefLikeType || !IsAdmittedCallType(parameter.Type)))
        { return null; }

        var inputs = ImmutableArray.CreateBuilder<IrTerm>(invocation.Arguments.Length + 1);
        var receiver = LowerBodyValue(invocation.Target, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(invocation, receiver.Continuation, receiver.Classification.Abstention); }
        block = receiver.Continuation;
        inputs.Add(Pin(invocation.Target, receiver.Value, block));

        List<IrVarId>? outputs = null;
        for (var index = 0; index < invocation.Arguments.Length; index++)
        {
            var argument = invocation.Arguments[index];
            if (argument.ArgumentKind != ArgumentKind.Explicit)
            { return null; }
            var parameter = argument.Parameter ?? signature.Parameters[index];
            if (parameter.RefKind is RefKind.Ref or RefKind.Out)
            {
                if (LowerDynamicReferenceArgument(argument.Value, parameter.RefKind, block, depth + 1, outputs ??= []) is not { } reference)
                { return null; }
                if (!reference.Classification.IsExact)
                { return Approximate(invocation, reference.Continuation, reference.Classification.Abstention); }
                block = reference.Continuation;
                inputs.Add(reference.Value);
                continue;
            }
            if (parameter.RefKind != RefKind.None && !parameter.RefKind.IsReadOnlyParameter())
            { return null; }
            var value = LowerBodyValue(argument.Value, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(invocation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            inputs.Add(Pin(argument.Value, value.Value, block));
        }

        return EmitUnknownRuntimeCall(invocation, inputs.MoveToImmutable(),
            signature.ReturnsVoid ? null : invocation.Type, block,
            "function-pointer-dispatch", outputs == null ? default : ToExposedOutputs(outputs));
    }
}
