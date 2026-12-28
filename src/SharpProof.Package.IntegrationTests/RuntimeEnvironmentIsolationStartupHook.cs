using System.Collections.Immutable;

public static class StartupHook
{
    public static void Initialize()
    {
        var temporaryDirectory = Environment.GetEnvironmentVariable("TMPDIR");
        var arguments = Environment.GetCommandLineArgs().ToImmutableArray();
        if (
            string.IsNullOrWhiteSpace(temporaryDirectory)
            || arguments.Length == 0
            || !string.Equals(Path.GetFileName(arguments[0]), Path.GetFileName(temporaryDirectory) + ".dll", StringComparison.Ordinal)
        )
        {
            return;
        }
        File.WriteAllText(Path.Combine(temporaryDirectory, "startup-hook-loaded"), "loaded");
    }
}
