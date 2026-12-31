namespace SharpProof.CompilerCollector;

internal static class CompilerCaptureIdentity
{
    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(
                "A compiler capture path is required.",
                nameof(path));
        }

        return Path.GetFullPath(path);
    }

    internal static string RootProjectPath(string projectDirectory, string path)
    {
        return Path.IsPathRooted(path) ? path : Path.Combine(projectDirectory, path);
    }

    internal static string CaptureVersion(Type type)
    {
        var value = type.Assembly.GetName().Version ??
            throw new InvalidOperationException(
                "The compiler version is unavailable.");
        return value.ToString();
    }

    internal static string CaptureMvid(Type type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return FormatMvid(type.Module.ModuleVersionId);
    }

    internal static string FormatMvid(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new InvalidOperationException(
                "The compiler MVID is not canonical.");
        }

        return value.ToString("D");
    }

}
