using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpProof.Tool;

internal static class DeveloperCommands
{
    internal static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        return RunAsync(args, output, error, SdkProbe.ReadAsync, cancellationToken);
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        Func<CancellationToken, Task<string>> discoverSdk, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(discoverSdk);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (args.Length == 0 || args is ["--help"] or ["-h"])
            {
                await output.WriteLineAsync(ToolResources.GetString(nameof(ToolResources.Help_DeveloperCommands)).AsMemory(), cancellationToken).ConfigureAwait(false);
                return 0;
            }

            // Commands with repeatable options parse their own arguments.
            if (args[0] == "conformance")
            {
                return await ConformanceCommand.RunAsync(args, output, cancellationToken).ConfigureAwait(false);
            }
            if (args[0] == "collect")
            {
                return await CollectCommand.RunAsync(args, output, cancellationToken).ConfigureAwait(false);
            }

            var options = CommandOptions.Parse(args);
            var format = CommandPresentationFormatter.ParseFormat(options.Get("format"));
            using var rendered = new StringWriter(CultureInfo.InvariantCulture) { NewLine = output.NewLine };
            CommandPresentation presentation;
            int exitCode;
            switch (args[0])
            {
                case "init":
                    options.Allow("project", "verification", "apply", "consumer-image", "local-feed", "format");
                    var initialized = await SetupInitializer.InitializeAsync(options.Required("project"), options.Get("verification") ?? "portable",
                        options.Has("apply"), options.Get("consumer-image"), options.Get("local-feed"), cancellationToken).ConfigureAwait(false);
                    await rendered.WriteAsync(initialized.Message.AsMemory(), cancellationToken).ConfigureAwait(false);
                    var generated = initialized.Files.Select(static file =>
                    {
                        ArgumentNullException.ThrowIfNull(file);
                        return new CommandGeneratedFile(file.Path, file.Written, file.Changed);
                    }).ToArray();
                    exitCode = 0;
                    presentation = CommandPresentation.CreateMessage("init", exitCode, rendered.ToString(),
                        ToolResources.GetString(nameof(ToolResources.Scope_Init)), generatedFiles: generated);
                    break;
                case "doctor" when !options.Has("project"):
                    options.Allow("format");
                    var sdk = (await discoverSdk(cancellationToken).ConfigureAwait(false)).Trim();
                    await rendered.WriteLineAsync(FormattableString.Invariant(
                        $"SDK={sdk}; runtime={Environment.Version}; RID={RuntimeInformation.RuntimeIdentifier}; OS={RuntimeInformation.OSArchitecture}; process={RuntimeInformation.ProcessArchitecture}.").AsMemory(), cancellationToken).ConfigureAwait(false);
                    await rendered.WriteLineAsync(ToolResources.GetString(nameof(ToolResources.Scope_DoctorDiscovery)).AsMemory(), cancellationToken).ConfigureAwait(false);
                    await rendered.WriteLineAsync(ToolResources.GetString(nameof(ToolResources.Message_DoctorNextSteps)).AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = 0;
                    presentation = CommandPresentation.CreateMessage("doctor", exitCode, rendered.ToString(),
                        ToolResources.GetString(nameof(ToolResources.Scope_DoctorDiscovery)));
                    break;
                case "doctor":
                    options.Allow("project", "verification", "format");
                    exitCode = await SetupDoctor.RunAsync(options.Required("project"), options.Get("verification"), rendered, cancellationToken).ConfigureAwait(false);
                    presentation = CommandPresentation.CreateMessage("doctor", exitCode, rendered.ToString());
                    break;
                case "verify":
                    options.Allow("project", "configuration", "framework", "verify-policy", "assumption-policy", "no-restore", "version", "sarif", "baseline", "write-baseline", "format");
                    var verified = await VerifyCommand.RunAsync(
                        options.Required("project"),
                        options.Get("configuration"),
                        options.Get("framework"),
                        options.Get("verify-policy"),
                        options.Get("assumption-policy"),
                        options.Has("no-restore"),
                        options.Get("version"),
                        cancellationToken,
                        options.Get("sarif"),
                        options.Get("baseline"),
                        options.Get("write-baseline")).ConfigureAwait(false);
                    await rendered.WriteLineAsync(verified.Message.AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = verified.ExitCode;
                    presentation = CommandPresentation.CreateMessage("verify", exitCode, rendered.ToString());
                    break;
                case "baseline":
                    options.Allow("result", "request", "compiler-manifest", "write", "check", "sarif", "format");
                    var writeTarget = options.Get("write");
                    var checkTarget = options.Get("check");
                    if ((writeTarget == null) == (checkTarget == null))
                    {
                        throw new ArgumentException("Specify either --write <baseline.json> or --check <baseline.json>.");
                    }
                    var baselineResultFile = options.Get("result") ?? DiscoverUniqueResultPath(Directory.GetCurrentDirectory());
                    var baselineEvidence = EvidenceSet.LoadExplainable(baselineResultFile, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    var baselineGeneratedFiles = new List<CommandGeneratedFile>();
                    if (options.Get("sarif") is { } baselineSarifPath)
                    {
                        await SarifExporter.WriteAsync(baselineEvidence, baselineSarifPath, Directory.GetCurrentDirectory(), cancellationToken).ConfigureAwait(false);
                        baselineGeneratedFiles.Add(new(Path.GetFullPath(baselineSarifPath)));
                    }
                    if (writeTarget != null)
                    {
                        var snapshot = BaselineRatchet.Create(baselineEvidence);
                        await BaselineRatchet.WriteAsync(snapshot, writeTarget, cancellationToken).ConfigureAwait(false);
                        var fullTarget = Path.GetFullPath(writeTarget);
                        baselineGeneratedFiles.Add(new(fullTarget));
                        await rendered.WriteLineAsync(FormattableString.Invariant(
                            $"Baseline written to {fullTarget} ({snapshot.UnknownClaims.Length} unknown, {snapshot.ProvenClaimIds.Length} proven).").AsMemory(), cancellationToken).ConfigureAwait(false);
                        exitCode = 0;
                    }
                    else
                    {
                        var loaded = await BaselineRatchet.ReadAsync(checkTarget!, cancellationToken).ConfigureAwait(false);
                        var evaluated = BaselineRatchet.Evaluate(loaded, baselineEvidence);
                        BaselineRatchet.WriteSummary(rendered, evaluated);
                        exitCode = evaluated.HasRegressions ? 1 : 0;
                    }
                    presentation = CommandPresentation.CreateMessage("baseline", exitCode, rendered.ToString(),
                        CommandPresentation.RetainedEvidenceScope, generatedFiles: baselineGeneratedFiles);
                    break;
                case "explain":
                    options.Allow("result", "request", "compiler-manifest", "claim", "outcome", "only-failures", "method", "sarif", "format");
                    var outcomes = ExplainFilter.ParseOutcomes(options.Get("outcome"), options.Has("only-failures"));
                    var filter = new ExplainFilter(options.Has("claim") ? options.Required("claim") : null,
                        outcomes.IsEmpty ? null : outcomes, options.Has("method") ? options.Required("method") : null);
                    var explainResultPath = options.Get("result") ?? DiscoverUniqueResultPath(Directory.GetCurrentDirectory());
                    var explained = EvidenceSet.LoadExplainable(explainResultPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    VerificationReport.Write(rendered, explained, filter);
                    if (options.Get("sarif") is { } explainSarifPath)
                    {
                        await SarifExporter.WriteAsync(explained, explainSarifPath, Directory.GetCurrentDirectory(), cancellationToken, filter).ConfigureAwait(false);
                    }
                    exitCode = 0;
                    presentation = CommandPresentation.CreateExplainFiltered(explained, filter, exitCode, rendered.ToString());
                    break;
                case "compare":
                    options.Allow("baseline", "current", "request", "compiler-manifest", "baseline-request", "baseline-compiler-manifest", "fail-on-regression", "format", "audit");
                    var baselinePath = options.Required("baseline");
                    var currentPath = options.Required("current");
                    var baseline = EvidenceSet.Load(baselinePath, options.Get("baseline-request"), options.Get("baseline-compiler-manifest"), cancellationToken);
                    var current = EvidenceSet.Load(currentPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    if (string.IsNullOrWhiteSpace(baseline.Artifact.Compilation.AssemblyIdentity) || string.IsNullOrWhiteSpace(baseline.Artifact.Compilation.TargetFramework) ||
                        baseline.Artifact.Compilation.AssemblyIdentity != current.Artifact.Compilation.AssemblyIdentity || baseline.Artifact.Compilation.TargetFramework != current.Artifact.Compilation.TargetFramework)
                    {
                        throw new InvalidDataException(ToolResources.GetString(nameof(ToolResources.Error_CompareIdentityMismatch)));
                    }
                    if (baseline.Artifact.SpecificationPackCatalogSha256 != current.Artifact.SpecificationPackCatalogSha256 ||
                        !baseline.Artifact.SpecificationPackIds.Order(StringComparer.Ordinal).SequenceEqual(current.Artifact.SpecificationPackIds.Order(StringComparer.Ordinal)))
                    {
                        throw new InvalidDataException(ToolResources.GetString(nameof(ToolResources.Error_CompareSpecPackMismatch)));
                    }
                    if (baseline.Request.VerifyPolicy != current.Request.VerifyPolicy || baseline.Request.AssumptionPolicy != current.Request.AssumptionPolicy)
                    {
                        throw new InvalidDataException(ToolResources.GetString(nameof(ToolResources.Error_ComparePolicyMismatch)));
                    }

                    var notes = new List<string>();
                    var baselineBudgets = baseline.Request.Budgets;
                    var currentBudgets = current.Request.Budgets;
                    if (baselineBudgets.QueryRlimit != currentBudgets.QueryRlimit || baselineBudgets.MethodRlimit != currentBudgets.MethodRlimit ||
                        baselineBudgets.MethodWallTimeMilliseconds != currentBudgets.MethodWallTimeMilliseconds || baselineBudgets.ProjectWallTimeMilliseconds != currentBudgets.ProjectWallTimeMilliseconds ||
                        baselineBudgets.MaxParallelism != currentBudgets.MaxParallelism || baselineBudgets.MaximumExpressionDepth != currentBudgets.MaximumExpressionDepth)
                    {
                        notes.Add(ToolResources.GetString(nameof(ToolResources.Note_CompareBudgetsDiffer)));
                    }
                    if (baseline.Response.Summary.Versions != current.Response.Summary.Versions)
                    {
                        notes.Add(ToolResources.GetString(nameof(ToolResources.Note_CompareVersionsDiffer)));
                    }

                    var changes = options.Has("audit")
                        ? VerificationAudit.Compare(baseline, current, cancellationToken)
                        : VerificationComparison.Compare(baseline.Response, current.Response);
                    foreach (var note in notes)
                    {
                        await rendered.WriteLineAsync(note.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    foreach (var change in changes)
                    {
                        await rendered.WriteLineAsync(($"{(change.IsRegression ? "REGRESSION" : "CHANGE")} {change.Kind}: {change.Identity}").AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    await rendered.WriteLineAsync(ToolResources.Format(
                        nameof(ToolResources.Summary_CompareResult),
                        changes.Count,
                        changes.Count(static change => { global::SharpProof.Internal.InputValidation.Require(change, nameof(change)); return change.IsRegression; })).AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = (options.Has("audit") || options.Has("fail-on-regression")) && changes.Any(static change =>
                    {
                        global::SharpProof.Internal.InputValidation.Require(change, nameof(change));
                        return change.IsRegression;
                    }) ? 1 : 0;
                    presentation = CommandPresentation.CreateCompare(changes, notes, exitCode, rendered.ToString());
                    break;
                case "expect-test":
                    options.Allow("result", "request", "compiler-manifest", "claim", "output", "accept", "format");
                    var expectedEvidence = EvidenceSet.LoadExplainable(options.Required("result"), options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    var expectedClaim = options.Required("claim");
                    var expectation = expectedEvidence.ClaimResults.SingleOrDefault(result => result.ClaimId == expectedClaim)
                        ?? throw new ArgumentException("The claim is absent from the supplied result.");
                    var testPath = Path.GetFullPath(options.Required("output"));
                    var difference = await ExpectTest.CompareAsync(testPath, expectation, options.Has("accept"), cancellationToken).ConfigureAwait(false);
                    exitCode = difference is null ? 0 : 1;
                    await rendered.WriteLineAsync((difference ?? "Expectation matches the retained evidence.").AsMemory(), cancellationToken).ConfigureAwait(false);
                    presentation = CommandPresentation.CreateMessage("expect-test", exitCode, rendered.ToString(),
                        CommandPresentation.RetainedEvidenceScope, generatedFiles: options.Has("accept") ? [new(testPath)] : []);
                    break;
                case "export-test":
                    options.Allow("project", "result", "request", "compiler-manifest", "claim", "method", "test-framework", "output", "workspace", "format", "playback", "property-test");
                    var projectPath = options.Required("project");
                    var resultPath = options.Get("result") ?? DiscoverUniqueResultPath(Directory.GetCurrentDirectory());
                    var testFramework = NUnitExporter.ParseTestFramework(options.Get("test-framework"));
                    var outputPath = options.Required("output");
                    var playback = options.Get("playback");
                    var propertyTest = options.Has("property-test");
                    if (propertyTest && (options.Has("method") || !options.Has("claim") || testFramework != RegressionTestFramework.NUnit))
                    { throw new ArgumentException("--property-test requires an explicit --claim and NUnit."); }
                    if (playback is not (null or "inplace"))
                    { throw new ArgumentException("--playback must be inplace."); }
                    var exported = EvidenceSet.Load(resultPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    var claimId = ResolveExportClaimId(exported.Response, options.Get("claim"), options.Get("method"));
                    var workspacePath = options.Get("workspace");
                    await NUnitExporter.ExportAsync(projectPath, exported, claimId, outputPath, workspacePath, testFramework, cancellationToken, playback == "inplace", propertyTest).ConfigureAwait(false);
                    var frameworkLabel = NUnitExporter.FormatFrameworkLabel(testFramework);
                    if (propertyTest)
                    { await rendered.WriteLineAsync("Generated deterministic samples. The claim remains Unknown.".AsMemory(), cancellationToken).ConfigureAwait(false); }
                    if (playback == "inplace")
                    {
                        await rendered.WriteLineAsync($"{frameworkLabel} playback ready in {outputPath}.".AsMemory(), cancellationToken).ConfigureAwait(false);
                        exitCode = 0;
                        presentation = CommandPresentation.CreateMessage("export-test", exitCode, rendered.ToString(),
                            ToolResources.GetString(nameof(ToolResources.Scope_ExportTest)), generatedFiles: [new(Path.GetFullPath(outputPath))]);
                        break;
                    }
                    await rendered.WriteLineAsync(ToolResources.Format(nameof(ToolResources.Summary_ExportProject), frameworkLabel).AsMemory(), cancellationToken).ConfigureAwait(false);
                    var exportedFiles = new List<CommandGeneratedFile>
                    {
                        new(Path.GetFullPath(Path.Combine(outputPath, "Regression.cs"))),
                        new(Path.GetFullPath(Path.Combine(outputPath, "SharpProof.Regression.csproj")))
                    };
                    if (workspacePath != null)
                    { exportedFiles.Add(new(Path.GetFullPath(Path.Combine(outputPath, "README.md")))); }
                    exitCode = 0;
                    presentation = CommandPresentation.CreateMessage("export-test", exitCode, rendered.ToString(),
                        ToolResources.GetString(nameof(ToolResources.Scope_ExportTest)), generatedFiles: exportedFiles);
                    break;
                default:
                    throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_UnknownCommand)));
            }
            cancellationToken.ThrowIfCancellationRequested();
            await CommandPresentationFormatter.WriteAsync(output, presentation, format, cancellationToken).ConfigureAwait(false);
            return exitCode;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or BadImageFormatException or Win32Exception or TimeoutException)
        {
            await error.WriteLineAsync(("SharpProof: " + exception.Message).AsMemory(), cancellationToken).ConfigureAwait(false);
            return 2;
        }
    }

    internal static string ResolveExportClaimId(SharpProof.Worker.Protocol.WorkerVerifyResponse response, string? claimId, string? methodFilter)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (claimId != null && methodFilter != null)
        {
            throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_ClaimOrMethodExclusive)));
        }
        if (claimId != null)
        {
            return claimId;
        }
        if (string.IsNullOrWhiteSpace(methodFilter))
        {
            throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_ClaimOrMethodRequired)));
        }
        var claims = response.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);
        var filter = new ExplainFilter(Outcomes: [SharpProof.Worker.Protocol.WorkerClaimOutcome.Refuted], MethodFilter: methodFilter);
        var matches = response.ClaimResults.Where(result =>
        {
            global::SharpProof.Internal.InputValidation.Require(result, nameof(result));
            return filter.Matches(claims[result.ClaimId], result);
        }).Select(static result => result.ClaimId).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_NoRefutedClaimMatchedMethod), methodFilter)),
            _ => throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_MultipleRefutedClaimsMatchedMethod), methodFilter, string.Join(", ", matches)))
        };
    }

    internal static string DiscoverUniqueResultPath(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDirectory);
        var candidates = new List<string>();
        var artifactResult = Path.Combine(rootDirectory, "artifacts", "sharpproof", "result.json");
        if (File.Exists(artifactResult))
        {
            candidates.Add(artifactResult);
        }
        var objDirectory = Path.Combine(rootDirectory, "obj");
        if (Directory.Exists(objDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(objDirectory, "result.json", SearchOption.AllDirectories))
            {
                var parent = Path.GetFileName(Path.GetDirectoryName(file));
                if (string.Equals(parent, "SharpProof", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(file);
                }
            }
        }
        return candidates.Count switch
        {
            1 => candidates[0],
            0 => throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_RequiredResultNotFound))),
            _ => throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_MultipleResultsFound), string.Join(", ", candidates.Order(StringComparer.Ordinal))))
        };
    }
}

internal sealed class CommandOptions
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    internal static CommandOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = new CommandOptions();
        for (var index = 1; index < args.Length; index++)
        {
            var raw = args[index];
            string key;
            string? inlineValue = null;
            if (raw.StartsWith("--", StringComparison.Ordinal))
            {
                if (raw.Length == 2)
                {
                    throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_ExpectedNamedOption)));
                }
                var equals = raw.IndexOf('=', 2);
                if (equals > 0)
                {
                    key = raw[2..equals];
                    inlineValue = raw[(equals + 1)..];
                }
                else
                {
                    key = raw[2..];
                }
            }
            else if (TryExpandShortOption(raw, out var expanded))
            {
                key = expanded;
            }
            else
            {
                throw new ArgumentException(ToolResources.GetString(nameof(ToolResources.Error_ExpectedNamedOption)));
            }

            var value = "true";
            var isSwitch = key is "fail-on-regression" or "apply" or "only-failures" or "no-restore" or "audit" or "property-test" or "accept";
            if (isSwitch)
            {
                if (inlineValue != null)
                {
                    throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_SwitchOptionTakesNoValue), key));
                }
            }
            else if (inlineValue != null)
            {
                if (inlineValue.Length == 0)
                {
                    throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_MissingOptionValue), key));
                }
                value = inlineValue;
            }
            else
            {
                if (++index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal) ||
                    TryExpandShortOption(args[index], out _))
                {
                    throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_MissingOptionValue), key));
                }

                value = args[index];
            }

            if (!options._values.TryAdd(key, value))
            {
                throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_DuplicateOption), key));
            }
        }

        return options;
    }

    private static bool TryExpandShortOption(string raw, out string expanded)
    {
        expanded = raw switch
        {
            "-p" => "project",
            "-r" => "result",
            "-f" => "format",
            "-o" => "output",
            "-c" => "claim",
            "-m" => "method",
            _ => string.Empty
        };
        return expanded.Length > 0;
    }

    internal void Allow(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var unknown = _values.Keys.FirstOrDefault(key =>
        {
            global::SharpProof.Internal.InputValidation.Require(key, nameof(key));
            return !keys.Contains(key, StringComparer.Ordinal);
        });
        if (unknown != null)
        {
            var suggestion = FindClosestOption(unknown, keys);
            var suffix = suggestion != null ? ToolResources.Format(nameof(ToolResources.Error_DidYouMeanOption), suggestion) : string.Empty;
            throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_UnknownOption), unknown, suffix));
        }
    }

    private static string? FindClosestOption(string unknown, string[] keys)
    {
        string? best = null;
        var bestDistance = 4;
        foreach (var candidate in keys)
        {
            var distance = EditDistance(unknown, candidate);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }
        return best;
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    internal string? Get(string key)
    {
        global::SharpProof.Internal.InputValidation.Require(key, nameof(key));
        return _values.TryGetValue(key, out var value) ? value : null;
    }

    internal bool Has(string key)
    {
        global::SharpProof.Internal.InputValidation.Require(key, nameof(key));
        return _values.ContainsKey(key);
    }

    internal string Required(string key)
    {
        return Get(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException(ToolResources.Format(nameof(ToolResources.Error_RequiredOption), key));
    }
}
