namespace SharpProof.Frontend;

/// <summary>
/// Compares symbols with full metadata names such as "System.Threading.Tasks.Task`1".
/// The expected name is compared in place, without splitting or copying it.
/// </summary>
internal static class MetadataTypeName
{
    /// <summary>
    /// Whether the type is top-level and has exactly this metadata name and namespace path.
    /// </summary>
    internal static bool Matches(ITypeSymbol? type, string metadataName)
    {
        metadataName = RepositoryParameterGuard.NotNull(metadataName, nameof(metadataName));
        var separator = metadataName.LastIndexOf('.');
        return type is { ContainingType: null } &&
            string.CompareOrdinal(metadataName, separator + 1, type.MetadataName, 0, int.MaxValue) == 0 &&
            IsPath(type.ContainingNamespace, metadataName, separator);
    }

    /// <summary>
    /// Whether the namespace has exactly this path from the global namespace.
    /// </summary>
    internal static bool IsNamespace(INamespaceSymbol? space, string path)
    {
        path = RepositoryParameterGuard.NotNull(path, nameof(path));
        return IsPath(space, path, path.Length);
    }

    // Compares the innermost segment first. End is the exclusive end of the
    // unmatched part of the path, and -1 once every segment has matched.
    private static bool IsPath(INamespaceSymbol? space, string path, int end)
    {
        for (; space is { IsGlobalNamespace: false }; space = space.ContainingNamespace)
        {
            var start = end - space.Name.Length;
            if (start < 0 || start > 0 && path[start - 1] != '.' ||
                string.CompareOrdinal(path, start, space.Name, 0, space.Name.Length) != 0)
            { return false; }
            end = start - 1;
        }
        return space != null && end < 0;
    }
}
