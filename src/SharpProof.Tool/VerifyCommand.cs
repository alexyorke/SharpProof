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
            var query = new List<string> { "msbuild", fullProjectPath, "-nologo", "-getItem:PackageReference,PackageVersion",
                "-getProperty:TargetFrameworks,SharpProofProfile,SharpProofVerify,_SharpProofToolsDirectory,ManagePackageVersionsCentrally,CentralPackageVersionOverrideEnabled,DesignTimeBuild,Language" };
            query.AddRange(arguments.Where(static argument => argument.StartsWith("-p:", StringComparison.Ordinal)));
            if (!string.IsNullOrWhiteSpace(configuration))
            {
                query.Add("-p:Configuration=" + configuration.Trim());
            }
            var targets = new Queue<string>();
            targets.Enqueue(framework?.Trim() ?? string.Empty);
            var missing = new List<(string Framework, string? VersionAttribute, bool AddVersion)>();
            var multiTarget = false;
            var baselineFramework = framework?.Trim();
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
                                if (usesBaseline && targets.Count > 1)
                                {
                                    return (1, "Select one target with --framework when writing or checking a baseline.");
                                }
                                baselineFramework = targets.Peek();
                                continue;
                            }
                        }
                    }
                    // Check inner builds individually. A successful compilation
                    // alone does not show that the verifier targets participated.
                    if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("SharpProofProfile", out var profile) &&
                        string.Equals(profile.GetString()?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
                    {
                        return (1, "SharpProofProfile is off. Enable a verification profile before running verify.");
                    }
                    if (properties.ValueKind == JsonValueKind.Object &&
                        (properties.TryGetProperty("SharpProofVerify", out var verify) && !string.Equals(verify.GetString(), "true", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(Metadata(properties, "DesignTimeBuild"), "true", StringComparison.OrdinalIgnoreCase) ||
                         Metadata(properties, "Language") is { Length: > 0 } language && !string.Equals(language, "C#", StringComparison.OrdinalIgnoreCase)))
                    {
                        return (1, "Project settings prevent SharpProofVerify from running. Enable verification for a regular C# build before running verify.");
                    }
                    if (noRestore && (properties.ValueKind != JsonValueKind.Object ||
                        !properties.TryGetProperty("_SharpProofToolsDirectory", out var tools) || string.IsNullOrWhiteSpace(tools.GetString())))
                    {
                        return (1, "SharpProof verifier targets are missing. Run verify without --no-restore to restore them.");
                    }
                    var references = root.GetProperty("Items").GetProperty("PackageReference").EnumerateArray().Where(static item =>
                    {
                        global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                        var id = item.GetProperty("Identity").GetString();
                        return string.Equals(id, "SharpProof", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(id, "SharpProof.Verifier", StringComparison.OrdinalIgnoreCase);
                    }).ToArray();
                    if (references.Length == 0)
                    {
                        var central = properties.ValueKind == JsonValueKind.Object &&
                            properties.TryGetProperty("ManagePackageVersionsCentrally", out var managed) &&
                            string.Equals(managed.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                        var noOverrides = central && properties.TryGetProperty("CentralPackageVersionOverrideEnabled", out var enabled) &&
                            string.Equals(enabled.GetString(), "false", StringComparison.OrdinalIgnoreCase);
                        string? pinned = null;
                        if (noOverrides)
                        {
                            foreach (var item in root.GetProperty("Items").GetProperty("PackageVersion").EnumerateArray())
                            {
                                if (string.Equals(item.GetProperty("Identity").GetString(), "SharpProof", StringComparison.OrdinalIgnoreCase))
                                { pinned = Metadata(item, "Version"); }
                            }
                            if (pinned != null && !string.IsNullOrWhiteSpace(packageVersion) &&
                                !string.Equals(packageVersion.Trim(), pinned, StringComparison.OrdinalIgnoreCase))
                            {
                                return (1, $"SharpProof is centrally pinned to {pinned}. Version overrides are disabled.");
                            }
                        }
                        missing.Add((target, !central ? "Version" : noOverrides ? null : "VersionOverride", noOverrides && pinned == null));
                    }
                    else if (!references.Any(IncludesBuildAssets))
                    {
                        return (1, "SharpProof package references exclude build assets. Include the verifier targets before running verify.");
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
                var references = new List<XElement>();
                foreach (var group in missing.GroupBy(static item => (item.VersionAttribute, item.AddVersion)))
                {
                    var reference = new XElement("PackageReference", new XAttribute("Include", "SharpProof"),
                        group.Key.VersionAttribute == null ? null : new XAttribute(group.Key.VersionAttribute, version), new XAttribute("PrivateAssets", "all"));
                    if (multiTarget || !string.IsNullOrWhiteSpace(framework))
                    {
                        // A single-target restore can import this before the
                        // project has assigned TargetFramework.
                        var condition = string.Join(" Or ", group.Select(static item =>
                            "'$(TargetFramework)' == '" + item.Framework + "'"));
                        reference.SetAttributeValue("Condition", multiTarget ? condition : "'$(TargetFramework)' == '' Or " + condition);
                    }
                    references.Add(reference);
                    if (group.Key.AddVersion)
                    {
                        references.Add(new XElement("PackageVersion", new XAttribute("Include", "SharpProof"),
                            new XAttribute("Version", version), reference.Attribute("Condition")));
                    }
                }
                // The global import also runs in project references. Only the
                // selected project was evaluated for a missing package.
                var projectCondition = "'$(MSBuildProjectFullPath)' == '" + ToolProcess.EscapeMsBuildPath(fullProjectPath) + "'";
                // Later project items can remove the early PackageReference.
                // Check activation in the actual inner build after all imports.
                var propsContent = new XElement("Project",
                    new XElement("ItemGroup", new XAttribute("Condition", projectCondition), references),
                    new XElement("Target", new XAttribute("Name", "_SharpProofRequireInjectedVerification"),
                        new XAttribute("AfterTargets", "Build"),
                        new XAttribute("Condition", projectCondition + " And '$(IsCrossTargetingBuild)' != 'true'"),
                        new XElement("Error", new XAttribute("Condition", "'$(_SharpProofVerifyActive)' != 'true'"),
                            new XAttribute("Text", "SharpProof verification did not run. Check the project's package references and build settings.")))).ToString();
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

            if (usesBaseline)
            {
                // A failed build can leave partial evidence. Never replace a
                // known baseline with the results of that build.
                if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(writeBaselinePath))
                { return (1, summary.TrimEnd()); }
                // The verifier scopes an explicit result path to its inner
                // framework directory when TargetFrameworks is set.
                if (multiTarget)
                {
                    var folder = Directory.EnumerateDirectories(temporaryDirectory!).FirstOrDefault(path =>
                        string.Equals(Path.GetFileName(path), baselineFramework, StringComparison.OrdinalIgnoreCase));
                    baselineResultPath = folder == null ? null : Path.Combine(folder, "result.json");
                }
                if (!File.Exists(baselineResultPath))
                {
                    return (1, summary + Environment.NewLine + "No verification result was produced for the requested baseline.");
                }
                var response = await EvidenceSet.LoadExplainableAsync(baselineResultPath, null, null, cancellationToken).ConfigureAwait(false);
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

    private static string? Metadata(JsonElement item, string name)
    {
        global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
        ArgumentException.ThrowIfNullOrEmpty(name);
        // MSBuild metadata names are case-insensitive. Its JSON preserves the project's spelling.
        foreach (var property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            { return property.Value.GetString(); }
        }
        return null;
    }

    private static bool IncludesBuildAssets(JsonElement item)
    {
        global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
        return (Metadata(item, "IncludeAssets") is not { } include || HasBuild(include)) &&
            !HasBuild(Metadata(item, "ExcludeAssets"));

        static bool HasBuild(string? assets)
        {
            return assets?.Split(';', StringSplitOptions.TrimEntries).Any(static value =>
                string.Equals(value, "build", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)) == true;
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
