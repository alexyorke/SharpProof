namespace SharpProof.Compiler.Semantics;

internal static class ContractSpecializationPolicy
{
    internal static bool TrySpecialize<TState, TResult>(
        TState state,
        Func<TState, TResult> specialize,
        out TResult result)
    {
        specialize = RepositoryParameterGuard.NotNull(specialize, nameof(specialize));
        try
        {
            result = specialize(state);
            return true;
        }
        catch (ArgumentException)
        {
            result = default!;
            return false;
        }
    }
}
