namespace SharpProof.Tool;

internal static class SdkProbe
{
    internal static async Task<string> ReadAsync(CancellationToken cancellationToken)
    {
        var (exitCode, output) = await ToolProcess.RunAsync(
            "dotnet", Environment.CurrentDirectory, TimeSpan.FromSeconds(15), cancellationToken, "--version").ConfigureAwait(false);
        return exitCode == 0 && !string.IsNullOrWhiteSpace(output)
            ? output : throw new InvalidOperationException("SDK discovery failed; check dotnet --version and global.json.");
    }
}
