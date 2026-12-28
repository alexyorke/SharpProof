using System.Runtime.InteropServices;
using System.Text.Json;
using NUnit.Framework;

internal static class TestRepository
{
    internal static string Relative(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return Path.GetRelativePath(FindRoot(), path).Replace('\\', '/');
    }

    internal static string FindRoot(string? start = null)
    {
        return RepositoryRoot.Find(start, "SharpProof.slnx", "global.json")
            ?? throw new DirectoryNotFoundException("Could not locate the SharpProof repository root.");
    }

    internal static async Task<JsonDocument> ReadSchemaAsync(string projectDirectory, string schemaFileName, CancellationToken cancellationToken = default)
    {
        System.ArgumentNullException.ThrowIfNull(projectDirectory);
        System.ArgumentNullException.ThrowIfNull(schemaFileName);
        var content = await File.ReadAllTextAsync(Path.Combine(FindRoot(), projectDirectory, schemaFileName), cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(content);
    }

    internal static void RequireCanonicalContainer()
    {
        if (
            OperatingSystem.IsLinux()
            && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && RuntimeInformation.OSArchitecture == Architecture.X64
            && string.Equals(Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER"), "1", StringComparison.Ordinal)
        )
        {
            return;
        }

        Assert.Ignore("This test needs the canonical Linux amd64 tooling container.");
    }
}
