namespace SharpProof.Compiler.Semantics;

// Applies a caller's binding only after the invocation's unary shape is checked.
internal static class ContractInvocationShape
{
    internal static TResult ApplySingleArgument<TState, TResult>(
        IInvocationOperation invocation,
        TState state,
        Func<IInvocationOperation, TState, TResult> bind,
        TResult rejected)
    {
        bind = RepositoryParameterGuard.NotNull(bind, nameof(bind));
        if (invocation.Arguments.Length != 1)
        {
            return rejected;
        }
        return bind(invocation, state);
    }
}
