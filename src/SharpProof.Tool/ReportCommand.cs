using System.Globalization;

namespace SharpProof.Tool;

/// <summary>
/// Builds the project with the opt-in analyzer property
/// SharpProofComplexityReportFile set, so the analyzer writes a
/// self-contained HTML complexity report during that build. The primary
/// surface is this command; the property is internal plumbing (the same
/// pattern as SharpProofVerifySarifFile for verify). Default behavior is
/// unchanged: without this command the property is unset and no report,
/// diagnostic, or verdict is produced.
/// </summary>
internal static class ReportCommand
{
    internal static Task<(int ExitCode, string Message)> RunAsync(
        string projectPath,
        string? configuration,
        string? framework,
        string complexityOutPath,
        bool noRestore,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(complexityOutPath);
        return RunAsync(projectPath, configuration, framework, complexityOutPath, noRestore,
            ToolProcess.RunAsync, cancellationToken);
    }

    internal static async Task<(int ExitCode, string Message)> RunAsync(
        string projectPath,
        string? configuration,
        string? framework,
        string complexityOutPath,
        bool noRestore,
        Func<string, string, TimeSpan, CancellationToken, string[], Task<(int ExitCode, string Output)>> runProcess,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(complexityOutPath);
        ArgumentNullException.ThrowIfNull(runProcess);
        cancellationToken.ThrowIfCancellationRequested();
        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
        {
            throw new FileNotFoundException("The project file to report on was not found.", fullProjectPath);
        }
        var fullReportPath = Path.GetFullPath(complexityOutPath);
        var projectDirectory = Path.GetDirectoryName(fullProjectPath)!;
        var arguments = new List<string>
        {
            "build",
            fullProjectPath,
            "--nologo",
            "-p:SharpProofComplexityReportFile=" + fullReportPath
        };
        if (!string.IsNullOrWhiteSpace(configuration))
        {
            arguments.Add("-c");
            arguments.Add(configuration.Trim());
        }
        if (!string.IsNullOrWhiteSpace(framework))
        {
            arguments.Add("-f");
            arguments.Add(framework.Trim());
        }
        if (noRestore)
        {
            arguments.Add("--no-restore");
        }
        var result = await runProcess("dotnet", projectDirectory, TimeSpan.FromMinutes(10), cancellationToken,
            [.. arguments]).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return (1, "SharpProof report build exited with code " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + "." + Environment.NewLine + result.Output);
        }
        if (!File.Exists(fullReportPath))
        {
            return (1, "No complexity report was produced at " + fullReportPath +
                ". Reference the SharpProof package (which carries the analyzer) in the project, or set SharpProofComplexityReportFile directly on a build of a project that does.");
        }
        return (0, string.Create(CultureInfo.InvariantCulture, $"Complexity report written to {fullReportPath}."));
    }
}
