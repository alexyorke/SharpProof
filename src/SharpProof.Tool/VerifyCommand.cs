using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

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
        CancellationToken cancellationToken,
        string? sarifPath = null,
        string? baselinePath = null,
        string? writeBaselinePath = null)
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
            cancellationToken,
            sarifPath,
            baselinePath,
            writeBaselinePath);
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
        CancellationToken cancellationToken,
        string? sarifPath = null,
        string? baselinePath = null,
        string? writeBaselinePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentNullException.ThrowIfNull(runProcess);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(baselinePath) && !string.IsNullOrWhiteSpace(writeBaselinePath))
        {
            throw new ArgumentException("Specify either --baseline or --write-baseline, not both.");
        }

        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
        {
            throw new FileNotFoundException("The project file to verify was not found.", fullProjectPath);
        }

        var projectDirectory = Path.GetDirectoryName(fullProjectPath)!;
        string? temporaryDirectory = null;
        string? baselineResultPath = null;
        try
        {
            var usesBaseline = !string.IsNullOrWhiteSpace(baselinePath) || !string.IsNullOrWhiteSpace(writeBaselinePath);
            var effectivePolicy = !string.IsNullOrWhiteSpace(verifyPolicy)
                ? verifyPolicy.Trim()
                : (usesBaseline ? "warn-on-unknown" : null);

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
            if (!string.IsNullOrWhiteSpace(effectivePolicy))
            {
                arguments.Add("-p:SharpProofVerifyPolicy=" + effectivePolicy);
            }
            if (!string.IsNullOrWhiteSpace(assumptionPolicy))
            {
                arguments.Add("-p:SharpProofAssumptionPolicy=" + assumptionPolicy.Trim());
            }
            if (!string.IsNullOrWhiteSpace(sarifPath))
            {
                arguments.Add("-p:SharpProofVerifySarifFile=" + Path.GetFullPath(sarifPath));
            }
            if (noRestore)
            {
                arguments.Add("--no-restore");
            }
            // Evaluate imports and conditions under the same properties as the build.
            // A comment or an unrelated item named SharpProof does not activate verification.
            var query = new List<string> { "msbuild", fullProjectPath, "-nologo", "-getItem:PackageReference", "-getProperty:TargetFrameworks" };
            query.AddRange(arguments.Where(static argument => argument.StartsWith("-p:", StringComparison.Ordinal)));
            if (!string.IsNullOrWhiteSpace(configuration))
            {
                query.Add("-p:Configuration=" + configuration.Trim());
            }
            var targets = new Queue<string>();
            targets.Enqueue(framework?.Trim() ?? string.Empty);
            var missing = new List<string>();
            var multiTarget = false;
            try
            {
                while (targets.TryDequeue(out var target))
                {
                    var evaluation = await runProcess("dotnet", projectDirectory, TimeSpan.FromMinutes(1), cancellationToken,
                        target.Length == 0 ? [.. query] : [.. query, "-p:TargetFramework=" + target]).ConfigureAwait(false);
                    if (evaluation.ExitCode != 0)
                    {
                        return (1, "Unable to evaluate package references. " + evaluation.Output);
                    }
                    using var document = JsonDocument.Parse(evaluation.Output);
                    var root = document.RootElement;
                    // TargetFramework is blank in an outer build. Its references
                    // are not necessarily the references of any of its inner builds.
                    if (root.TryGetProperty("Properties", out var properties) &&
                        properties.GetProperty("TargetFrameworks").GetString() is { Length: > 0 } frameworks)
                    {
                        // Restore can visit all frameworks even for a selected build.
                        // Scope an injected reference to the selected inner build.
                        multiTarget = true;
                        if (target.Length == 0)
                        {
                            foreach (var inner in frameworks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                            {
                                targets.Enqueue(inner);
                            }
                            if (targets.Count > 0)
                            {
                                continue;
                            }
                        }
                    }
                    if (!root.GetProperty("Items").GetProperty("PackageReference").EnumerateArray().Any(static item =>
                    {
                        global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                        var id = item.GetProperty("Identity").GetString();
                        return string.Equals(id, "SharpProof", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(id, "SharpProof.Verifier", StringComparison.OrdinalIgnoreCase);
                    }))
                    {
                        missing.Add(target);
                    }
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return (1, "Unable to read evaluated package references. " + error.Message);
            }

            var alreadyReferenced = missing.Count == 0;
            if (!alreadyReferenced || usesBaseline)
            {
                temporaryDirectory = Path.Combine(Path.GetTempPath(), "sharpproof-verify-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(temporaryDirectory);
            }
            if (usesBaseline)
            {
                baselineResultPath = Path.Combine(temporaryDirectory!, "result.json");
                arguments.Add("-p:SharpProofVerifyResultFile=" + baselineResultPath);
            }
            if (!alreadyReferenced)
            {
                var version = ResolvePackageVersion(packageVersion);
                var injectProps = Path.Combine(temporaryDirectory!, "SharpProof.ZeroInvasion.props");
                var reference = new XElement("PackageReference", new XAttribute("Include", "SharpProof"),
                    new XAttribute("Version", version), new XAttribute("PrivateAssets", "all"));
                if (multiTarget || !string.IsNullOrWhiteSpace(framework))
                {
                    // TargetFrameworks may be declared only in the outer build.
                    // In a single-target restore this early import can also run
                    // before the project has assigned TargetFramework.
                    var condition = string.Join(" Or ", missing.Select(static target =>
                        "'$(TargetFramework)' == '" + target + "'"));
                    reference.SetAttributeValue("Condition", multiTarget ? condition : "'$(TargetFramework)' == '' Or " + condition);
                }
                // The global import also runs in project references. Only the
                // selected project was evaluated for a missing package.
                var projectCondition = "'$(MSBuildProjectFullPath)' == '" + ToolProcess.EscapeMsBuildPath(fullProjectPath) + "'";
                var propsContent = new XElement("Project", new XElement("ItemGroup",
                    new XAttribute("Condition", projectCondition), reference)).ToString();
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

            if (usesBaseline && File.Exists(baselineResultPath))
            {
                var response = EvidenceSet.LoadExplainable(baselineResultPath!, null, null, cancellationToken);
                if (!string.IsNullOrWhiteSpace(writeBaselinePath))
                {
                    var baseline = BaselineRatchet.Create(response);
                    await BaselineRatchet.WriteAsync(baseline, writeBaselinePath, cancellationToken).ConfigureAwait(false);
                    var fullBaseline = Path.GetFullPath(writeBaselinePath);
                    summary += string.Create(CultureInfo.InvariantCulture,
                        $"{Environment.NewLine}Baseline written to {fullBaseline} ({baseline.UnknownClaims.Length} unknown, {baseline.ProvenClaimIds.Length} proven).");
                    return (result.ExitCode == 0 ? 0 : 1, summary.TrimEnd());
                }

                var loadedBaseline = await BaselineRatchet.ReadAsync(baselinePath!, cancellationToken).ConfigureAwait(false);
                var evaluation = BaselineRatchet.Evaluate(loadedBaseline, response);
                using var writer = new StringWriter(CultureInfo.InvariantCulture);
                BaselineRatchet.WriteSummary(writer, evaluation);
                summary += Environment.NewLine + writer.ToString();
                var exit = evaluation.HasRegressions || result.ExitCode != 0 ? 1 : 0;
                return (exit, summary.TrimEnd());
            }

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
