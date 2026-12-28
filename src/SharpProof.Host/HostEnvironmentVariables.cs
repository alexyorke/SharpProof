namespace SharpProof.Host;

// Keep contract readers and the trusted child-process allowlist in agreement.
internal static class HostEnvironmentVariables
{
    internal const string Container = "SHARPPROOF_CONTAINER";
    internal const string ContainerContract = "SHARPPROOF_CONTAINER_CONTRACT";
    internal const string NativeRoot = "SHARPPROOF_NATIVE_ROOT";
    internal const string NativeCacheDir = "SHARPPROOF_NATIVE_CACHE_DIR";
    internal const string PreferBundledWorker = "SHARPPROOF_PREFER_BUNDLED_WORKER";
    internal const string BundledWorkerPath = "SHARPPROOF_BUNDLED_WORKER_PATH";
    internal const string DotNetHostPath = "DOTNET_HOST_PATH";
    internal const string NuGetPackages = "NUGET_PACKAGES";
    internal const string XdgCacheHome = "XDG_CACHE_HOME";
    internal const string LocalAppData = "LOCALAPPDATA";
}
