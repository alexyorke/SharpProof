using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
namespace SharpProof.Gates;

internal static class TrustedPlatformAssemblyPaths
{
    /// <summary>
    /// One shared reference per platform assembly. Each separately created reference loads its own copy of the metadata.
    /// </summary>
    internal static ImmutableArray<MetadataReference> References { get; } =
        [.. Get().Select(static path => MetadataReference.CreateFromFile(path))];

    internal static ImmutableArray<string> Get()
    {
        var trustedPlatformAssemblies =
            AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ??
            throw new InvalidOperationException(
                "Trusted platform assemblies are unavailable.");
        return [.. trustedPlatformAssemblies.Split(Path.PathSeparator)];
    }
}
