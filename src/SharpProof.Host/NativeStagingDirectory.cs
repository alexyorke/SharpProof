namespace SharpProof.Host;

// Resolves a writable staging directory for verified native solver snapshots.
// Enterprise environments with noexec /tmp or AppLocker/WDAC allowlists can
// direct staging to an approved local path via SHARPPROOF_NATIVE_CACHE_DIR.
internal static class NativeStagingDirectory
{
    internal static DirectoryInfo CreateSubdirectory(string? configuredRoot = null)
    {
        var root = configuredRoot ?? Environment.GetEnvironmentVariable(HostEnvironmentVariables.NativeCacheDir);
        if (string.IsNullOrWhiteSpace(root))
        {
#if NET7_0_OR_GREATER
            return Directory.CreateTempSubdirectory("sharpproof-native-");
#else
            return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sharpproof-native-" + Guid.NewGuid().ToString("N")));
#endif
        }

        var validatedRoot = ValidateRootPath(root);
        Directory.CreateDirectory(validatedRoot);
        return Directory.CreateDirectory(Path.Combine(validatedRoot, "sharpproof-native-" + Guid.NewGuid().ToString("N")));
    }

    internal static string ValidateRootPath(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var trimmed = root.Trim();
        if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("SHARPPROOF_NATIVE_CACHE_DIR must be a fully qualified directory path.", nameof(root));
        }

        return Path.GetFullPath(trimmed);
    }
}
