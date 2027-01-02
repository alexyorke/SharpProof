namespace SharpProof.Frontend;

internal static class CompilerMethodScopes
{
    internal static IEnumerable<ISymbol> Enumerate(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        for (ISymbol? current = method; current is IMethodSymbol or IPropertySymbol or IEventSymbol;
             current = current is IMethodSymbol currentMethod ? currentMethod.AssociatedSymbol ?? currentMethod.ContainingSymbol : current.ContainingSymbol)
        { yield return current; }

        for (var type = method.ContainingType; type != null;
             type = type.ContainingType)
        {
            yield return type;
        }

        if (method.ContainingAssembly != null)
        {
            yield return method.ContainingAssembly;
        }
    }
}
