using System.Runtime.CompilerServices;
using SharpProof.Host;

namespace SharpProof.BuildTasks;

internal static class BuildTasksAssemblyResolver
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        PackageAssemblyResolver.EnsureRegistered(typeof(BuildTasksAssemblyResolver).Assembly);
    }
}
