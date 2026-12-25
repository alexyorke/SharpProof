using System.Globalization;
using System.Reflection;

namespace SharpProof.Tool;

internal static class VerifyCommand
{
    internal static Task<(int ExitCode, string Message)> RunAsync(
        string projectPath,
        string? configuration,
        string? framework,
        string? verifyPolicy,
        string? assumptionPolicy,
        bool noRestore,
        string? packageVersion,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        return RunAsync(
            projectPath,
            configuration,
            framework,
            verifyPolicy,
            assumptionPolicy,
            noRestore,
            packageVersion,
            ToolProcess.RunAsync,
            cancellationToken);
    }

    internal static async Task<(int ExitCode, string Message)> RunAsync(
        string projectPath,
        string? configuration,
        string? framework,
        string? verifyPolicy,
        string? assumptionPolicy,
        bool noRestore,
        string? packageVersion,
        Func<string, string, TimeSpan, CancellationToken, string[], Task<(int ExitCode, string Output)>> runProcess,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentNullException.ThrowIfNull(runProcess);
        cancellationToken.ThrowIfCancellationRequested();

        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
        {
            throw new FileNotFoundException("The project file to verify was not found.", fullProjectPath);
        }

        var projectDirectory = Path.GetDirectoryName(fullProjectPath)!;
        var projectText = await File.ReadAllTextAsync(fullProjectPath, cancellationToken).ConfigureAwait(false);
        var alreadyReferenced = projectText.Contains("Include=\"SharpProof\"", StringComparison.OrdinalIgnoreCase) ||
            projectText.Contains("Include=\"SharpProof.Verifier\"", StringComparison.OrdinalIgnoreCase);

        string? temporaryDirectory = null;
        try
        {
            var arguments = new List<string>
            {
                "build",
                fullProjectPath,
                "--nologo",
                "-p:SharpProofVerify=true"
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
            if (!string.IsNullOrWhiteSpace(verifyPolicy))
            {
                arguments.Add("-p:SharpProofVerifyPolicy=" + verifyPolicy.Trim());
            }
            if (!string.IsNullOrWhiteSpace(assumptionPolicy))
            {
                arguments.Add("-p:SharpProofAssumptionPolicy=" + assumptionPolicy.Trim());
            }
            if (noRestore)
            {
                arguments.Add("--no-restore");
            }
            if (!alreadyReferenced)
            {
                var version = ResolvePackageVersion(packageVersion);
                temporaryDirectory = Path.Combine(Path.GetTempPath(), "sharpproof-verify-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(temporaryDirectory);
                var injectProps = Path.Combine(temporaryDirectory, "SharpProof.ZeroInvasion.props");
                var propsContent = string.Create(CultureInfo.InvariantCulture,
                    $"<Project>\n  <ItemGroup>\n    <PackageReference Include=\"SharpProof\" Version=\"{version}\" PrivateAssets=\"all\" />\n  </ItemGroup>\n</Project>\n");
                await File.WriteAllTextAsync(injectProps, propsContent, cancellationToken).ConfigureAwait(false);
                arguments.Add("-p:CustomBeforeMicrosoftCommonProps=" + injectProps);
            }

            var result = await runProcess(
                "dotnet",
                projectDirectory,
                TimeSpan.FromMinutes(10),
                cancellationToken,
                [.. arguments]).ConfigureAwait(false);

            var mode = alreadyReferenced ? "project-referenced" : "zero-invasion";
            var summary = string.Create(CultureInfo.InvariantCulture,
                $"SharpProof verify ({mode}) exited with code {result.ExitCode}.{Environment.NewLine}{result.Output}");
            return (result.ExitCode == 0 ? 0 : 1, summary.TrimEnd());
        }
        finally
        {
            if (temporaryDirectory != null && Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, recursive: true);
            }
        }
    }

    internal static string ResolvePackageVersion(string? overrideVersion)
    {
        var informational = typeof(VerifyCommand).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return ResolvePackageVersion(overrideVersion, informational);
    }

    internal static string ResolvePackageVersion(string? overrideVersion, string? informationalVersion)
    {
        if (!string.IsNullOrWhiteSpace(overrideVersion))
        {
            return overrideVersion.Trim();
        }
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informationalVersion[..plus] : informationalVersion;
        }
        return "1.0.0";
    }
}
