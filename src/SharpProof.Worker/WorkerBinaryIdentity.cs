using System.Collections.Immutable;
using SharpProof.Host;
using SharpProof.Ir;

namespace SharpProof.Worker;

// Cache identity of the worker runtime: the SharpProof and Z3 managed
// assemblies shipped beside the worker (and in its shared package folders)
// plus the native Z3 library digest.
internal static class WorkerBinaryIdentity
{
    private static readonly ImmutableArray<string> SharedWorkerAssemblyNames =
    [
        "Microsoft.Z3.dll",
        "SharpProof.Smt.dll"
    ];

    private static readonly ImmutableArray<string> SharedNetStandardAssemblyNames =
    [
        "SharpProof.CompilerArtifact.dll",
        "SharpProof.Ir.dll",
        "SharpProof.Specs.dll",
        "SharpProof.Worker.Protocol.dll"
    ];

    internal static async Task<string> ComputeSha256Async(
        string workerPath,
        string? z3LibrarySha256 = null)
    {
        workerPath = RepositoryParameterGuard.NotNull(workerPath, nameof(workerPath));
        var path = Path.GetFullPath(workerPath);
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            throw new FileNotFoundException(
                "The managed worker binary must be an existing .dll.",
                path);
        }

        var directory = Path.GetDirectoryName(path) ??
            throw new ArgumentException(
                "The managed worker binary path must include a directory.",
                nameof(workerPath));
        var filesByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "SharpProof.*.dll")
            .Append(Path.Combine(directory, "Microsoft.Z3.dll"))
            .Where(File.Exists))
        {
            filesByName[Path.GetFileName(file)] = file;
        }
        if (PackageAssemblyResolver.TryGetPackageToolsDirectory(path, out var toolsDirectory))
        {
            AddSharedAssemblies(filesByName, Path.Combine(toolsDirectory, "shared", "worker"), SharedWorkerAssemblyNames);
            AddSharedAssemblies(filesByName, Path.Combine(toolsDirectory, "shared", "netstandard2.0"), SharedNetStandardAssemblyNames);
        }
        using var hash = new CanonicalHashWriter();
        foreach (var entry in filesByName.OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(entry.Value).ConfigureAwait(false);
            hash.Add(entry.Key).Add(bytes.ToImmutableArray());
        }
        return hash.Add("z3.native").Add(z3LibrarySha256 ?? string.Empty).Finish();
    }

    private static void AddSharedAssemblies(
        Dictionary<string, string> filesByName,
        string sharedDirectory,
        ImmutableArray<string> assemblyNames)
    {
        foreach (var name in assemblyNames)
        {
            var candidate = Path.Combine(sharedDirectory, name);
            if (!filesByName.ContainsKey(name) && File.Exists(candidate))
            {
                filesByName.Add(name, candidate);
            }
        }
    }
}
