namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerFunctionPointerInvocation(
        IFunctionPointerInvocationOperation invocation, IrBlockId block, int depth)
    {
        if (!CSharpOperationSemantics.IsEnum(invocation.Type) ||
            (invocation.Target?.Type as IFunctionPointerTypeSymbol)?.Signature is not { } signature ||
            signature.ReturnsByRef ||
            signature.ReturnType is not { TypeKind: TypeKind.Enum } ||
            invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax ||
            syntax.ArgumentList.Arguments.Count != invocation.Arguments.Length ||
            invocation.Arguments.Length != signature.Parameters.Length ||
            signature.Parameters.Any(parameter =>
                parameter.Type.IsRefLikeType || !IsAdmittedCallType(parameter.Type)))
        { return null; }

        // The shared DynamicBinding loop pins the target and each by-value
        // argument, routes ref/out through LowerDynamicReferenceArgument and
        // exposes their outputs, exactly as this loop did. Only the ref-kind
        // source differs (signature parameter, not the operation, with `in`
        // lowering by value) and the explicit-argument check aborts mid-loop,
        // so both are supplied as hooks; the admitted enum result type keeps
        // the tail free of any compilation requirement.
        return DynamicBinding(invocation, invocation.Target,
            [.. invocation.Arguments.Select(static argument => argument.Value)], null, block, depth,
            FunctionPointerDispatchBoundary, invocation.Type,
            argumentRefKind: index =>
            {
                var kind = (invocation.Arguments[index].Parameter ?? signature.Parameters[index]).RefKind;
                return kind is RefKind.Ref or RefKind.Out ? kind : RefKind.None;
            },
            argumentValidator: index => invocation.Arguments[index].ArgumentKind == ArgumentKind.Explicit);
    }
}
