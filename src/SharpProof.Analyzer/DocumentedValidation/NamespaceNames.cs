namespace SharpProof.Analyzer;

internal static class NamespaceNames
{
    internal static string Of(INamespaceSymbol? space)
    {
        if (space is null || space.IsGlobalNamespace)
        {
            return string.Empty;
        }

        var parent = Of(space.ContainingNamespace);
        return parent.Length == 0 ? space.Name : parent + "." + space.Name;
    }
}
