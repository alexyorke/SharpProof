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
            ReturnsByRefOrReadonly(signature) ||
            invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax ||
            syntax.ArgumentList.Arguments.Count != invocation.Arguments.Length ||
            invocation.Arguments.Length != signature.Parameters.Length ||
            signature.Parameters.Any(parameter =>
                parameter.Type.IsRefLikeType || !IsAdmittedCallType(parameter.Type)))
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
            FunctionPointerDispatchBoundary, signature.ReturnsVoid ? signature.ReturnType : invocation.Type,
            argumentRefKind: index =>
            {
                var kind = (invocation.Arguments[index].Parameter ?? signature.Parameters[index]).RefKind;
                return kind.IsReadOnlyParameter() ? RefKind.Ref : kind;
            },
            argumentValidator: index => invocation.Arguments[index].ArgumentKind == ArgumentKind.Explicit);
    }
}
