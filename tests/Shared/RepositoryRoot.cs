internal static class RepositoryRoot
{
    internal static string? Find(string? start, string marker, string secondaryMarker)
    {
        System.ArgumentNullException.ThrowIfNull(marker);
        System.ArgumentNullException.ThrowIfNull(secondaryMarker);
        var directory = new DirectoryInfo(start ?? System.AppContext.BaseDirectory);
        while (
            directory != null
            && (!File.Exists(Path.Combine(directory.FullName, marker)) || !File.Exists(Path.Combine(directory.FullName, secondaryMarker)))
        )
        {
            directory = directory.Parent;
        }
        return directory?.FullName;
    }
}

internal static class DotnetRoot
{
    /// <summary>The .NET installation running the tests; GitHub's runners and other platforms set DOTNET_ROOT.</summary>
    internal static string Path { get; } = System.Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root ? root : "/usr/share/dotnet";
}
