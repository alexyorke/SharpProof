namespace SharpProof.Worker;

internal static class ExplicitThrowSites
{
    internal static ImmutableArray<string> Types(IrFactory factory, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        System.ArgumentNullException.ThrowIfNull(factory);
        return [.. IrOperationSites.ThrownTypes(factory, site).Distinct(StringComparer.Ordinal)];
    }

    internal static bool IsExact(IrFactory factory, OperationId site)
    { System.ArgumentNullException.ThrowIfNull(factory, nameof(factory)); RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site)); return IrOperationSites.IsExactThrow(factory, site); }

    internal static string TypeName(string identity)
    {
        System.ArgumentNullException.ThrowIfNull(identity);
        var separator = identity.LastIndexOf("::", StringComparison.Ordinal);
        return separator < 0 ? identity : identity[(separator + 2)..];
    }
}
