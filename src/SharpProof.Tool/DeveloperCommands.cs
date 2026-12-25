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
                await output.WriteLineAsync(("SharpProof developer tools\n  init --project <csproj> [--verification portable|native|container] [--apply] [--consumer-image <digest-pinned-image>]\n  doctor [--project <csproj> [--verification portable|container]]\n  verify --project <csproj> [--configuration Debug|Release] [--framework <tfm>] [--verify-policy <policy>] [--assumption-policy <policy>] [--no-restore] [--version <version>]\n  collect --output <manifest.json> --assembly-name <name> --source <file.cs>... [--reference <ref.dll>...] [--define <SYM>...] [@args.rsp]\n  explain --result <json> [--claim <id>]\n  compare --baseline <json> --current <json> [--fail-on-regression]\n  export-test --project <csproj> --result <json> --claim <id> --output <new-directory> [--workspace <root>]\n  conformance --document <openapi.json> --base-url <local-url> [--header \"Name: value\"]... [--timeout <seconds>] [--allow-writes] [--allow-remote] [--output <report.json>]\nNamed commands accept --format text|json|markdown (default text). Init previews setup unless --apply is present. Evidence paths: --request <json> --compiler-manifest <json>; comparison also accepts --baseline-request and --baseline-compiler-manifest. Exit codes: 0 success, 1 setup/regression failure, 2 invalid arguments/evidence.").AsMemory(), cancellationToken).ConfigureAwait(false);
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
                        "Project setup plan; no restore, build, proof, or consumer execution.", generatedFiles: generated);
                    break;
                case "doctor" when !options.Has("project"):
                    options.Allow("format");
                    var sdk = (await discoverSdk(cancellationToken).ConfigureAwait(false)).Trim();
                    await rendered.WriteLineAsync(FormattableString.Invariant(
                        $"SDK={sdk}; runtime={Environment.Version}; RID={RuntimeInformation.RuntimeIdentifier}; OS={RuntimeInformation.OSArchitecture}; process={RuntimeInformation.ProcessArchitecture}.").AsMemory(), cancellationToken).ConfigureAwait(false);
                    await rendered.WriteLineAsync("SDK discovery only; no project evaluation, restore, build, or solver execution.".AsMemory(), cancellationToken).ConfigureAwait(false);
                    await rendered.WriteLineAsync("Build your consumer with SharpProof, or pass --project, to check its actual configuration and native solver.".AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = 0;
                    presentation = CommandPresentation.CreateMessage("doctor", exitCode, rendered.ToString(),
                        "SDK discovery only; no project evaluation, restore, build, or solver execution.");
                    break;
                case "doctor":
                    options.Allow("project", "verification", "format");
                    exitCode = await SetupDoctor.RunAsync(options.Required("project"), options.Get("verification"), rendered, cancellationToken).ConfigureAwait(false);
                    presentation = CommandPresentation.CreateMessage("doctor", exitCode, rendered.ToString());
                    break;
                case "verify":
                    options.Allow("project", "configuration", "framework", "verify-policy", "assumption-policy", "no-restore", "version", "format");
                    var verified = await VerifyCommand.RunAsync(
                        options.Required("project"),
                        options.Get("configuration"),
                        options.Get("framework"),
                        options.Get("verify-policy"),
                        options.Get("assumption-policy"),
                        options.Has("no-restore"),
                        options.Get("version"),
                        cancellationToken).ConfigureAwait(false);
                    await rendered.WriteLineAsync(verified.Message.AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = verified.ExitCode;
                    presentation = CommandPresentation.CreateMessage("verify", exitCode, rendered.ToString());
                    break;
                case "explain":
                    options.Allow("result", "request", "compiler-manifest", "claim", "outcome", "only-failures", "method", "format");
                    var explainResultPath = options.Get("result") ?? DiscoverUniqueResultPath(Directory.GetCurrentDirectory());
                    var outcomes = ExplainFilter.ParseOutcomes(options.Get("outcome"), options.Has("only-failures"));
                    var filter = new ExplainFilter(options.Get("claim"), outcomes.IsEmpty ? null : outcomes, options.Get("method"));
                    var explained = EvidenceSet.LoadExplainable(explainResultPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    VerificationReport.Write(rendered, explained, filter);
                    exitCode = 0;
                    presentation = CommandPresentation.CreateExplainFiltered(explained, filter, exitCode, rendered.ToString());
                    break;
                case "compare":
                    options.Allow("baseline", "current", "request", "compiler-manifest", "baseline-request", "baseline-compiler-manifest", "fail-on-regression", "format");
                    var baselinePath = options.Required("baseline");
                    var currentPath = options.Required("current");
                    var baseline = EvidenceSet.Load(baselinePath, options.Get("baseline-request"), options.Get("baseline-compiler-manifest"), cancellationToken);
                    var current = EvidenceSet.Load(currentPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    if (string.IsNullOrWhiteSpace(baseline.Artifact.Compilation.AssemblyIdentity) || string.IsNullOrWhiteSpace(baseline.Artifact.Compilation.TargetFramework) ||
                        baseline.Artifact.Compilation.AssemblyIdentity != current.Artifact.Compilation.AssemblyIdentity || baseline.Artifact.Compilation.TargetFramework != current.Artifact.Compilation.TargetFramework)
                    {
                        throw new InvalidDataException("Compare evidence for the same assembly identity and target framework.");
                    }
                    if (baseline.Artifact.SpecificationPackCatalogSha256 != current.Artifact.SpecificationPackCatalogSha256 ||
                        !baseline.Artifact.SpecificationPackIds.Order(StringComparer.Ordinal).SequenceEqual(current.Artifact.SpecificationPackIds.Order(StringComparer.Ordinal)))
                    {
                        throw new InvalidDataException("Compare evidence using the same specification-pack selection and catalog.");
                    }
                    if (baseline.Request.VerifyPolicy != current.Request.VerifyPolicy || baseline.Request.AssumptionPolicy != current.Request.AssumptionPolicy)
                    {
                        throw new InvalidDataException("Compare evidence using the same verification and assumption policies.");
                    }

                    var notes = new List<string>();
                    var baselineBudgets = baseline.Request.Budgets;
                    var currentBudgets = current.Request.Budgets;
                    if (baselineBudgets.QueryRlimit != currentBudgets.QueryRlimit || baselineBudgets.MethodRlimit != currentBudgets.MethodRlimit ||
                        baselineBudgets.MethodWallTimeMilliseconds != currentBudgets.MethodWallTimeMilliseconds || baselineBudgets.ProjectWallTimeMilliseconds != currentBudgets.ProjectWallTimeMilliseconds ||
                        baselineBudgets.MaxParallelism != currentBudgets.MaxParallelism || baselineBudgets.MaximumExpressionDepth != currentBudgets.MaximumExpressionDepth)
                    {
                        notes.Add("NOTE Verification budgets differ; outcome changes may reflect different resource limits.");
                    }
                    if (baseline.Response.Summary.Versions != current.Response.Summary.Versions)
                    {
                        notes.Add("NOTE Worker or API-spec versions differ; outcome changes may reflect changes in verification semantics.");
                    }

                    var changes = VerificationComparison.Compare(baseline.Response, current.Response);
                    foreach (var note in notes)
                    {
                        await rendered.WriteLineAsync(note.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    foreach (var change in changes)
                    {
                        await rendered.WriteLineAsync(($"{(change.IsRegression ? "REGRESSION" : "CHANGE")} {change.Kind}: {change.Identity}").AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    await rendered.WriteLineAsync(($"{changes.Count} changes; {changes.Count(static change => { global::SharpProof.Internal.InputValidation.Require(change, nameof(change)); return change.IsRegression; })} regressions. Existing verifier policy still applies.").AsMemory(), cancellationToken).ConfigureAwait(false);
                    exitCode = options.Has("fail-on-regression") && changes.Any(static change =>
                    {
                        global::SharpProof.Internal.InputValidation.Require(change, nameof(change));
                        return change.IsRegression;
                    }) ? 1 : 0;
                    presentation = CommandPresentation.CreateCompare(changes, notes, exitCode, rendered.ToString());
                    break;
                case "export-test":
                    options.Allow("project", "result", "request", "compiler-manifest", "claim", "method", "test-framework", "output", "workspace", "format");
                    var projectPath = options.Required("project");
                    var resultPath = options.Get("result") ?? DiscoverUniqueResultPath(Directory.GetCurrentDirectory());
                    var testFramework = NUnitExporter.ParseTestFramework(options.Get("test-framework"));
                    var outputPath = options.Required("output");
                    var exported = EvidenceSet.Load(resultPath, options.Get("request"), options.Get("compiler-manifest"), cancellationToken);
                    var claimId = ResolveExportClaimId(exported.Response, options.Get("claim"), options.Get("method"));
                    var workspacePath = options.Get("workspace");
                    await NUnitExporter.ExportAsync(projectPath, exported, claimId, outputPath, workspacePath, testFramework, cancellationToken).ConfigureAwait(false);
                    var frameworkLabel = NUnitExporter.FormatFrameworkLabel(testFramework);
                    await rendered.WriteLineAsync((frameworkLabel + " regression project exported. Consumer code was not executed. Run dotnet test in the canonical container.").AsMemory(), cancellationToken).ConfigureAwait(false);
                    var exportedFiles = new List<CommandGeneratedFile>
                    {
                        new(Path.GetFullPath(Path.Combine(outputPath, "Regression.cs"))),
                        new(Path.GetFullPath(Path.Combine(outputPath, "SharpProof.Regression.csproj")))
                    };
                    if (workspacePath != null)
                    { exportedFiles.Add(new(Path.GetFullPath(Path.Combine(outputPath, "README.md")))); }
                    exitCode = 0;
                    presentation = CommandPresentation.CreateMessage("export-test", exitCode, rendered.ToString(),
                        "Generated from validated stored evidence; consumer code was not executed.", generatedFiles: exportedFiles);
                    break;
                default:
                    throw new ArgumentException("Unknown command. Run sharpproof --help.");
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
            throw new ArgumentException("Specify either --claim or --method, not both.");
        }
        if (claimId != null)
        {
            return claimId;
        }
        if (string.IsNullOrWhiteSpace(methodFilter))
        {
            throw new ArgumentException("Required option --claim (or --method).");
        }
        var claims = response.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);
        var matches = response.ClaimResults.Where(result =>
        {
            global::SharpProof.Internal.InputValidation.Require(result, nameof(result));
            if (result.Outcome != SharpProof.Worker.Protocol.WorkerClaimOutcome.Refuted)
            {
                return false;
            }
            var claim = claims[result.ClaimId];
            var displayName = result.Presentation?.Name ?? claim.CallableId;
            return displayName.Contains(methodFilter, StringComparison.OrdinalIgnoreCase) ||
                claim.CallableId.Contains(methodFilter, StringComparison.OrdinalIgnoreCase);
        }).Select(static result => result.ClaimId).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ArgumentException("No refuted claim matched --method '" + methodFilter + "'."),
            _ => throw new ArgumentException("Multiple refuted claims matched --method '" + methodFilter + "'; specify --claim: " + string.Join(", ", matches))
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
            0 => throw new ArgumentException("Required option --result (no result.json was found under artifacts/sharpproof or obj/*/SharpProof)."),
            _ => throw new ArgumentException("Multiple result.json files were found; specify one with --result: " + string.Join(", ", candidates.Order(StringComparer.Ordinal)))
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
                    throw new ArgumentException("Expected a named --option.");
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
                throw new ArgumentException("Expected a named --option.");
            }

            var value = "true";
            var isSwitch = key is "fail-on-regression" or "apply" or "only-failures" or "no-restore";
            if (isSwitch)
            {
                if (inlineValue != null)
                {
                    throw new ArgumentException("Switch option --" + key + " does not take a value.");
                }
            }
            else if (inlineValue != null)
            {
                if (inlineValue.Length == 0)
                {
                    throw new ArgumentException("Missing value for --" + key);
                }
                value = inlineValue;
            }
            else
            {
                if (++index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Missing value for --" + key);
                }

                value = args[index];
            }

            if (!options._values.TryAdd(key, value))
            {
                throw new ArgumentException("Duplicate option --" + key);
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
            var suffix = suggestion != null ? " Did you mean --" + suggestion + "?" : string.Empty;
            throw new ArgumentException("Unknown option --" + unknown + suffix);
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
        return Get(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("Required option --" + key);
    }
}
