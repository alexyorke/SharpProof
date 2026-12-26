using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace SharpProof.Host;

// Resolves deduplicated netstandard2.0 assemblies shipped under tools/shared/worker
// and tools/shared/netstandard2.0 when SharpProof.Host, SharpProof.BuildTasks, or
// SharpProof.Worker runs from a packaged tools/net{6,8,10} runtime closure.
internal static class PackageAssemblyResolver
{
    private static readonly ImmutableArray<string> SharedFolders = ["worker", "netstandard2.0"];
    private static readonly ConditionalWeakTable<AssemblyLoadContext, object> RegisteredContexts = new();
    private static readonly object RegistrationGate = new();

    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Registers the packaged shared-assembly resolver before any dependent type in tools/shared loads.")]
    internal static void Initialize()
    {
        EnsureRegistered(typeof(PackageAssemblyResolver).Assembly);
    }

    internal static void EnsureRegistered(Assembly anchorAssembly)
    {
        ArgumentNullException.ThrowIfNull(anchorAssembly);
        Register(AssemblyLoadContext.GetLoadContext(anchorAssembly) ?? AssemblyLoadContext.Default, anchorAssembly.Location);
    }

    internal static void Register(AssemblyLoadContext context, string assemblyLocation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(assemblyLocation);
        if (!TryGetPackageToolsDirectory(assemblyLocation, out var toolsDirectory))
        {
            return;
        }
        lock (RegistrationGate)
        {
            if (RegisteredContexts.TryGetValue(context, out _))
            {
                return;
            }
            RegisteredContexts.Add(context, new object());
        }
        context.Resolving += (loadContext, assemblyName) =>
        {
            var path = ResolveSharedAssemblyPath(toolsDirectory, assemblyName.Name);
            return path is null ? null : loadContext.LoadFromAssemblyPath(path);
        };
    }

    internal static bool TryGetPackageToolsDirectory(string assemblyLocation, out string toolsDirectory)
    {
        ArgumentNullException.ThrowIfNull(assemblyLocation);
        toolsDirectory = string.Empty;
        if (string.IsNullOrWhiteSpace(assemblyLocation) || !Path.IsPathFullyQualified(assemblyLocation))
        {
            return false;
        }
        var directory = Path.GetDirectoryName(assemblyLocation);
        var parent = directory is null ? null : Path.GetDirectoryName(directory);
        if (directory is null || parent is null ||
            Path.GetFileName(directory) is not ("net6" or "net8" or "net10") ||
            !string.Equals(Path.GetFileName(parent), "tools", StringComparison.Ordinal))
        {
            return false;
        }
        toolsDirectory = parent;
        return true;
    }

    internal static string? ResolveSharedAssemblyPath(string toolsDirectory, string? assemblyName)
    {
        ArgumentNullException.ThrowIfNull(toolsDirectory);
        if (string.IsNullOrWhiteSpace(assemblyName) ||
            assemblyName.Contains('/', StringComparison.Ordinal) ||
            assemblyName.Contains('\\', StringComparison.Ordinal) ||
            assemblyName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }
        foreach (var folder in SharedFolders)
        {
            var candidate = Path.Combine(toolsDirectory, "shared", folder, assemblyName + ".dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    internal static string ResolveManagedZ3Path(string toolsDirectory, string runtimeFolder)
    {
        ArgumentNullException.ThrowIfNull(toolsDirectory);
        ArgumentNullException.ThrowIfNull(runtimeFolder);
        var shared = Path.Combine(toolsDirectory, "shared", "worker", "Microsoft.Z3.dll");
        return File.Exists(shared)
            ? shared
            : Path.Combine(toolsDirectory, runtimeFolder, "Microsoft.Z3.dll");
    }
}
