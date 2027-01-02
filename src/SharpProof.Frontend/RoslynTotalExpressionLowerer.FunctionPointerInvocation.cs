namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerFunctionPointerInvocation(
        IFunctionPointerInvocationOperation invocation, IrBlockId block, int depth)
    {
        // The signature dispatches as an unknown call with all effects (the
        // callee address is opaque); DynamicBinding below decides admission
        // per argument and havocs the result, so result/parameter types need
        // no gate here. Ref-returning signatures stay refused: a by-ref
        // result aliases callee storage the havoc result cannot represent.
        if ((invocation.Target?.Type as IFunctionPointerTypeSymbol)?.Signature is not { } signature ||
            ReturnsByRefOrReadonly(signature) ||
            invocation.Arguments.Length != signature.Parameters.Length)
        { return null; }

        // The shared DynamicBinding loop pins the target and each by-value
        // argument, routes ref/out/in/ref readonly through
        // LowerDynamicReferenceArgument and exposes their outputs, exactly as
        // this loop did. Only the ref-kind source differs (signature parameter,
        // not the operation, with read-only reference parameters treated as
        // mutable ref outputs since the callee is opaque) and the
        // explicit-argument check aborts mid-loop, so both are supplied as
        // hooks; the explicit result type keeps the tail free of any
        // compilation requirement.
        return DynamicBinding(invocation, invocation.Target,
            [.. invocation.Arguments.Select(static argument => argument.Value)], null, block, depth,
            FunctionPointerDispatchBoundary, invocation.Type ?? signature.ReturnType,
            argumentRefKind: index =>
            {
                var kind = (invocation.Arguments[index].Parameter ?? signature.Parameters[index]).RefKind;
                return kind.IsReadOnlyParameter() ? RefKind.Ref : kind;
            },
            argumentValidator: index => invocation.Arguments[index].ArgumentKind == ArgumentKind.Explicit);
    }
}
