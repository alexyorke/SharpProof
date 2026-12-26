using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using SharpProof.Host;

namespace SharpProof.BuildTasks;

internal static class BuildTasksAssemblyResolver
{
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Registers the packaged shared-assembly resolver in the MSBuild task load context before dependent types load.")]
    internal static void Initialize()
    {
        PackageAssemblyResolver.EnsureRegistered(typeof(BuildTasksAssemblyResolver).Assembly);
    }
}
