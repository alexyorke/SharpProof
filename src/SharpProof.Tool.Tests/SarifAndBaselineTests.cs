using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Tool;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool.Tests;

[TestFixture]
public sealed class SarifAndBaselineTests
{
    [Test]
    public void AuditRequiresCompleteEvidenceForChangedMethodsAndInvalidatedInputs()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var response = CreateResponse("C.cs", [("claim", WorkerClaimOutcome.Proven, WorkerClaimReason.None, [])]);
        var method = response.Manifest.Callables.Single().CallableId;
        var source = new CompilerReachableSourceArtifact
        {
            CollectionComplete = true,
            Roots = [new() { CallableId = method, BodyId = "1" }],
            Bodies = [new() { BodyId = "1", MethodIdentity = method, CallsComplete = true, SourceSha256 = "before" }]
        };
        var artifact = new CompilerManifestArtifact { ReachableSource = source };
        var baseline = new EvidenceSet(response, new(), artifact);
        Assert.That(VerificationAudit.Compare(baseline, baseline, cancellation), Is.Empty);
        var changed = artifact with
        {
            ReachableSource = source with { Bodies = [source.Bodies[0] with { SourceSha256 = "after" }] }
        };
        var verified = VerificationAudit.Compare(baseline, new(response, new(), changed), cancellation);
        Assert.That(verified.Single().Kind, Is.EqualTo("Changed method verified"));
        var trusted = response with
        {
            ClaimResults = [response.ClaimResults[0] with
            {
                Assumptions = [new() { Id = "assume", Kind = WorkerAssumptionKind.UserAssume, Used = true }]
            }]
        };
        var incomplete = VerificationAudit.Compare(baseline, new(trusted, new(), changed), cancellation);
        Assert.That(incomplete.Where(change => change.IsRegression).Select(change => change.Identity),
            Is.EquivalentTo(new[] { "claim", method }));
        var upgraded = CreateResponse("C.cs", [("claim", WorkerClaimOutcome.Proven, WorkerClaimReason.None, [])], "2.0.0");
        Assert.That(VerificationAudit.Compare(baseline, new(upgraded, new(), artifact), cancellation)
            .Any(change => change.Kind == "Changed method verified"), Is.True);
        Assert.That(VerificationAudit.ChangedRoots(source, source with { Roots = [] }, cancellation), Is.Null);
    }

    [Test]
    public void AuditTracksChangedDependenciesAcrossLineShiftsAndCycles()
    {
        var baseline = new CompilerReachableSourceArtifact
        {
            CollectionComplete = true,
            Roots = [new() { CallableId = "A", BodyId = "1" }, new() { CallableId = "C", BodyId = "3" }],
            Bodies =
            [
                new() { MethodIdentity = "A", BodyId = "1", SourceSha256 = "a", CallsComplete = true, Callees = ["2"] },
                new() { MethodIdentity = "B", BodyId = "2", SourceSha256 = "b", CallsComplete = true, Callees = ["1"] },
                new() { MethodIdentity = "C", BodyId = "3", SourceSha256 = "c", CallsComplete = true }
            ]
        };
        var moved = baseline with
        {
            Roots = [new() { CallableId = "A", BodyId = "4" }, new() { CallableId = "C", BodyId = "6" }],
            Bodies =
            [
                baseline.Bodies[0] with { BodyId = "4", Callees = ["5"] },
                baseline.Bodies[1] with { BodyId = "5", Callees = ["4"] },
                baseline.Bodies[2] with { BodyId = "6" }
            ]
        };
        var cancellation = TestContext.CurrentContext.CancellationToken;
        Assert.That(VerificationAudit.ChangedRoots(baseline, moved, cancellation), Is.Empty);
        var changed = moved with { Bodies = moved.Bodies.SetItem(1, moved.Bodies[1] with { SourceSha256 = "updated" }) };
        Assert.That(VerificationAudit.ChangedRoots(baseline, changed, cancellation)!.Single(), Is.EqualTo("A"));
        Assert.That(VerificationAudit.ChangedRoots(null, changed, cancellation), Is.Null);
    }

    [Test]
    public async Task SarifExporterProducesValidSarif210WithRulesLocationsAndCounterexamples()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-sarif-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "src", "Counter.cs");
            var response = CreateResponse(
                sourcePath,
                [
                    ("claim-proven", WorkerClaimOutcome.Proven, WorkerClaimReason.None, []),
                    ("claim-refuted", WorkerClaimOutcome.Refuted, WorkerClaimReason.None,
                    [
                        new WorkerModelValue { Variable = "parameter:0", Kind = "String", Value = "\"\\u000a\\u0009\\u0000\"" },
                        new WorkerModelValue { Variable = "parameter:1", Kind = "Double", Value = "NaN" }
                    ]),
                    ("claim-unknown", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, [])
                ],
                workerVersion: "");

            var sarifPath = Path.Combine(root, "out", "sharpproof.sarif");
            await SarifExporter.WriteAsync(response, sarifPath, root, ct);
            Assert.That(File.Exists(sarifPath), Is.True);

            using var reportWriter = new StringWriter(CultureInfo.InvariantCulture);
            VerificationReport.Write(reportWriter, response);
            Assert.That(reportWriter.ToString(), Does.Contain("Counterexample text: \"\\n\\t\\0\" (String)"));

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath, ct));
            var rootElement = document.RootElement;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rootElement.GetProperty("$schema").GetString(), Is.EqualTo(SarifExporter.SchemaUri));
                Assert.That(rootElement.GetProperty("version").GetString(), Is.EqualTo("2.1.0"));
                var run = rootElement.GetProperty("runs")[0];
                var driver = run.GetProperty("tool").GetProperty("driver");
                Assert.That(driver.GetProperty("name").GetString(), Is.EqualTo("SharpProof"));
                Assert.That(driver.GetProperty("version").GetString(), Is.EqualTo("1.0.0"));
                var rules = driver.GetProperty("rules").EnumerateArray().ToArray();
                Assert.That(rules.Select(static r => r.GetProperty("id").GetString()),
                    Is.EqualTo(ImmutableArray.Create("SP0051", "SP0047", "SP0053")));
                Assert.That(rules.All(static r => !string.IsNullOrWhiteSpace(r.GetProperty("helpUri").GetString())), Is.True);

                var results = run.GetProperty("results").EnumerateArray().ToArray();
                Assert.That(results, Has.Length.EqualTo(3));

                var proven = results.Single(static r => r.GetProperty("ruleId").GetString() == "SP0053");
                Assert.That(proven.GetProperty("level").GetString(), Is.EqualTo("note"));

                var refuted = results.Single(static r => r.GetProperty("ruleId").GetString() == "SP0051");
                Assert.That(refuted.GetProperty("level").GetString(), Is.EqualTo("error"));
                Assert.That(refuted.GetProperty("message").GetProperty("text").GetString(),
                    Does.Contain("Counterexample: text = \"\\n\\t\\0\", amount = double.NaN."));
                var physical = refuted.GetProperty("locations")[0].GetProperty("physicalLocation");
                Assert.That(physical.GetProperty("artifactLocation").GetProperty("uri").GetString(), Is.EqualTo("src/Counter.cs"));
                Assert.That(physical.GetProperty("region").GetProperty("startLine").GetInt32(), Is.EqualTo(10));

                var unknown = results.Single(static r => r.GetProperty("ruleId").GetString() == "SP0047");
                Assert.That(unknown.GetProperty("level").GetString(), Is.EqualTo("warning"));
                Assert.That(unknown.GetProperty("message").GetProperty("text").GetString(), Does.Contain("SolverIncomplete"));
            }

            // Relative path outside baseDirectory and blank location path
            var outsideUri = SarifExporter.NormalizeArtifactUri("/other/location/File.cs", root);
            Assert.That(outsideUri, Is.EqualTo("/other/location/File.cs"));
            Assert.That(SarifExporter.NormalizeArtifactUri(Path.Combine(root, "src", "C# Demo%2F.cs"), root),
                Is.EqualTo("src/C%23%20Demo%252F.cs"));
            Assert.That(SarifExporter.NormalizeArtifactUri(@"C:\Work\Source #1.cs", null),
                Is.EqualTo("file:///C:/Work/Source%20%231.cs"));
            var blankLocationResponse = CreateResponse("", [("claim-1", WorkerClaimOutcome.Proven, WorkerClaimReason.None, [])]);
            var blankSarif = SarifExporter.Serialize(blankLocationResponse);
            using var blankDoc = JsonDocument.Parse(blankSarif);
            Assert.That(blankDoc.RootElement.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("locations").GetArrayLength(), Is.Zero);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task BaselineRatchetRoundTripsAndEnforcesAllRegressionAndResolutionRules()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-baseline-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var refutedResponse = CreateResponse("C.cs", [("c-ref", WorkerClaimOutcome.Refuted, WorkerClaimReason.None, [])]);
            Assert.Throws<InvalidOperationException>((Action)(() => BaselineRatchet.Create(refutedResponse)));

            var initial = CreateResponse("C.cs",
            [
                ("c-proven", WorkerClaimOutcome.Proven, WorkerClaimReason.None, []),
                ("c-legacy-1", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, []),
                ("c-legacy-2", WorkerClaimOutcome.Unknown, WorkerClaimReason.ResourceLimit, [])
            ]);
            var baseline = BaselineRatchet.Create(initial, "MyLib", "net8.0");
            var baselinePath = Path.Combine(root, "nested", "sharpproof-baseline.json");
            await BaselineRatchet.WriteAsync(baseline, baselinePath, ct);

            var loaded = await BaselineRatchet.ReadAsync(baselinePath, ct);
            Assert.That(loaded.UnknownClaims.Select(static u => u.ClaimId), Is.EqualTo(ImmutableArray.Create("c-legacy-1", "c-legacy-2")));
            Assert.That(loaded.ProvenClaimIds, Is.EqualTo(ImmutableArray.Create("c-proven")));

            // Same unknowns pass with 0 regressions; resolving one reports stale/resolved entry and still passes
            var improved = CreateResponse("C.cs",
            [
                ("c-proven", WorkerClaimOutcome.Proven, WorkerClaimReason.None, []),
                ("c-legacy-1", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, []),
                ("c-legacy-2", WorkerClaimOutcome.Proven, WorkerClaimReason.None, [])
            ]);
            var passEval = BaselineRatchet.Evaluate(loaded, improved);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(passEval.HasRegressions, Is.False);
                Assert.That(passEval.BaselinedUnknownClaims, Is.EqualTo(ImmutableArray.Create("c-legacy-1")));
                Assert.That(passEval.ResolvedBaselineEntries, Is.EqualTo(ImmutableArray.Create("c-legacy-2")));
            }

            // Refuted + new Unknown + Proven->Unknown regression all fail
            var refutedLegacy = CreateResponse("C.cs", [("c-legacy-1", WorkerClaimOutcome.Refuted, WorkerClaimReason.None, [])]);
            var refutedEvaluation = BaselineRatchet.Evaluate(loaded, refutedLegacy);
            Assert.That(refutedEvaluation.RefutedClaims, Does.Contain("c-legacy-1"));
            Assert.That(refutedEvaluation.ResolvedBaselineEntries, Does.Not.Contain("c-legacy-1"));
            var regressed = CreateResponse("C.cs",
            [
                ("c-proven", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, []),
                ("c-legacy-1", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, []),
                ("c-new-unk", WorkerClaimOutcome.Unknown, WorkerClaimReason.UnsupportedBody, []),
                ("c-refuted", WorkerClaimOutcome.Refuted, WorkerClaimReason.None, [])
            ]);
            var failEval = BaselineRatchet.Evaluate(loaded, regressed);
            using var summaryWriter = new StringWriter(CultureInfo.InvariantCulture);
            BaselineRatchet.WriteSummary(summaryWriter, failEval);
            var summary = summaryWriter.ToString();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failEval.HasRegressions, Is.True);
                Assert.That(failEval.RefutedClaims, Is.EqualTo(ImmutableArray.Create("c-refuted")));
                Assert.That(failEval.NewUnknownClaims, Is.EqualTo(ImmutableArray.Create("c-new-unk")));
                Assert.That(failEval.RegressedFromProvenClaims, Is.EqualTo(ImmutableArray.Create("c-proven")));
                Assert.That(failEval.ResolvedBaselineEntries, Is.EqualTo(ImmutableArray.Create("c-legacy-2")));
                Assert.That(summary, Does.Contain("REFUTED c-refuted")
                    .And.Contain("REGRESSED PROVEN->UNKNOWN c-proven")
                    .And.Contain("NEW UNKNOWN c-new-unk")
                    .And.Contain("RESOLVED BASELINE c-legacy-2"));
            }

            // Invalid baseline JSON & missing files
            Assert.Throws<InvalidDataException>((Action)(() => BaselineRatchet.Deserialize("null")));
            Assert.Throws<InvalidDataException>((Action)(() => BaselineRatchet.Deserialize("{\"schemaVersion\": 99, \"unknownClaims\": [], \"provenClaimIds\": []}")));
            Assert.Throws<InvalidDataException>((Action)(() => BaselineRatchet.Deserialize("{\"schemaVersion\": 1}")));
            Assert.ThrowsAsync<FileNotFoundException>((Func<Task>)(async () => await BaselineRatchet.ReadAsync(Path.Combine(root, "missing.json"), ct)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task BaselineRequiresTheSelectedFrameworksEvidence()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-cli-multitarget-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            var baseline = Path.Combine(root.FullName, "baseline.json");
            await File.WriteAllTextAsync(project, "<Project />", ct);
            var produceResult = true;
            var buildFailed = false;
            var outcome = WorkerClaimOutcome.Proven;
            async Task<(int, string)> Run(string command, string directory, TimeSpan timeout, CancellationToken token, string[] args)
            {
                ArgumentNullException.ThrowIfNull(args);
                if (args[0] == "msbuild")
                {
                    return (0, """{"Properties":{"TargetFrameworks":"net8.0;net10.0"},"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}""");
                }
                if (produceResult)
                {
                    const string prefix = "-p:SharpProofVerifyResultFile=";
                    var path = args.Single(static arg => arg.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
                    var target = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "net10.0"));
                    var reason = outcome == WorkerClaimOutcome.Unknown ? WorkerClaimReason.SolverIncomplete : WorkerClaimReason.None;
                    var response = CreateResponse("C.cs", [("claim", outcome, reason, [])]);
                    await File.WriteAllTextAsync(Path.Combine(target.FullName, Path.GetFileName(path)), WorkerProtocolJson.SerializeResponse(response), token);
                }
                return buildFailed ? (1, "Compilation failed") : (0, "ok");
            }

            var write = await VerifyCommand.RunAsync(project, null, "net10.0", null, null, false, null, Run, ct, writeBaselinePath: baseline);
            Assert.That(write.ExitCode, Is.Zero, write.Message);
            Assert.That(File.Exists(baseline), Is.True);
            var original = await File.ReadAllTextAsync(baseline, ct);
            buildFailed = true;
            outcome = WorkerClaimOutcome.Unknown;
            var failed = await VerifyCommand.RunAsync(project, null, "net10.0", null, null, false, null, Run, ct, writeBaselinePath: baseline);
            Assert.That(failed.ExitCode, Is.EqualTo(1), failed.Message);
            Assert.That(await File.ReadAllTextAsync(baseline, ct), Is.EqualTo(original));
            buildFailed = false;
            outcome = WorkerClaimOutcome.Refuted;
            var check = await VerifyCommand.RunAsync(project, null, "net10.0", null, null, false, null, Run, ct, baselinePath: baseline);
            Assert.That(check.ExitCode, Is.EqualTo(1), check.Message);
            produceResult = false;
            var missing = await VerifyCommand.RunAsync(project, null, "net10.0", null, null, false, null, Run, ct, baselinePath: baseline);
            Assert.That(missing.ExitCode, Is.EqualTo(1), missing.Message);
            var ambiguous = await VerifyCommand.RunAsync(project, null, null, null, null, false, null, Run, ct, baselinePath: baseline);
            Assert.That(ambiguous.Message, Does.Contain("--framework"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task VerifyAndBaselineAndExplainCommandsSupportSarifAndRatchetEndToEnd()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-cli-ratchet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var resultPath = Path.Combine(root, "result.json");
            var sarifPath = Path.Combine(root, "out.sarif");
            var baselinePath = Path.Combine(root, "baseline.json");
            var initial = CreateResponse(Path.Combine(root, "C.cs"),
            [
                ("c-proven", WorkerClaimOutcome.Proven, WorkerClaimReason.None, []),
                ("c-unk", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, [])
            ]);
            await File.WriteAllTextAsync(resultPath, WorkerProtocolJson.SerializeResponse(initial), ct);

            // baseline --write + --sarif via DeveloperCommands
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var writeExit = await DeveloperCommands.RunAsync(
                ["baseline", "--result", resultPath, "--write", baselinePath, "--sarif", sarifPath],
                stdout, stderr, ct);
            Assert.That(writeExit, Is.Zero, stderr.ToString());
            Assert.That(File.Exists(baselinePath), Is.True);
            Assert.That(File.Exists(sarifPath), Is.True);

            var originalBaseline = await File.ReadAllTextAsync(baselinePath, ct);
            var failedPath = Path.Combine(root, "failed.json");
            var failed = initial with
            {
                Manifest = new(),
                CallableResults = [],
                ClaimResults = [],
                RunStatus = WorkerRunStatus.Failed,
                FailureReason = WorkerRunFailureReason.InputUnavailable,
                Errors = [new() { Code = "input.unavailable", Message = "fixture failure" }]
            };
            WorkerProtocolJson.SealManifest(failed.Manifest);
            await File.WriteAllTextAsync(failedPath, WorkerProtocolJson.SerializeResponse(failed), ct);
            Assert.That(await DeveloperCommands.RunAsync(
                ["baseline", "--result", failedPath, "--write", baselinePath], stdout, stderr, ct), Is.Not.Zero);
            Assert.That(await File.ReadAllTextAsync(baselinePath, ct), Is.EqualTo(originalBaseline));
            Assert.That(await DeveloperCommands.RunAsync(
                ["baseline", "--result", failedPath, "--check", baselinePath], stdout, stderr, ct), Is.Not.Zero);
            Assert.That(stdout.ToString(), Does.Not.Contain("RESOLVED BASELINE"));

            // baseline --check passes on identical result
            var checkPass = await DeveloperCommands.RunAsync(
                ["baseline", "--result", resultPath, "--check", baselinePath],
                stdout, stderr, ct);
            Assert.That(checkPass, Is.Zero);

            // baseline --check fails on newly introduced unknown
            var regressed = CreateResponse(Path.Combine(root, "C.cs"),
            [
                ("c-proven", WorkerClaimOutcome.Proven, WorkerClaimReason.None, []),
                ("c-unk", WorkerClaimOutcome.Unknown, WorkerClaimReason.SolverIncomplete, []),
                ("c-new", WorkerClaimOutcome.Unknown, WorkerClaimReason.ResourceLimit, [])
            ]);
            var regressedResultPath = Path.Combine(root, "regressed.json");
            await File.WriteAllTextAsync(regressedResultPath, WorkerProtocolJson.SerializeResponse(regressed), ct);
            var checkFail = await DeveloperCommands.RunAsync(
                ["baseline", "--result", regressedResultPath, "--check", baselinePath],
                stdout, stderr, ct);
            Assert.That(checkFail, Is.EqualTo(1));

            // baseline validation errors (neither or both --write/--check)
            Assert.That(await DeveloperCommands.RunAsync(["baseline", "--result", resultPath], stdout, stderr, ct), Is.EqualTo(2));
            Assert.That(await DeveloperCommands.RunAsync(["baseline", "--result", resultPath, "--write", baselinePath, "--check", baselinePath], stdout, stderr, ct), Is.EqualTo(2));

            // explain --sarif exports SARIF 2.1.0
            var explainSarif = Path.Combine(root, "explain.sarif");
            var explainExit = await DeveloperCommands.RunAsync(
                ["explain", "--result", resultPath, "--only-failures", "--sarif", explainSarif],
                stdout, stderr, ct);
            Assert.That(explainExit, Is.Zero);
            Assert.That(File.Exists(explainSarif), Is.True);
            using var filtered = JsonDocument.Parse(await File.ReadAllTextAsync(explainSarif, ct));
            var visible = filtered.RootElement.GetProperty("runs")[0].GetProperty("results");
            Assert.That(visible.GetArrayLength(), Is.EqualTo(1));
            Assert.That(visible[0].GetProperty("ruleId").GetString(), Is.EqualTo("SP0047"));

            // verify command with --sarif, --write-baseline, --baseline
            var projectPath = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SharpProof\" Version=\"1.0.0\" /></ItemGroup></Project>", ct);

            Assert.ThrowsAsync<ArgumentException>((Func<Task>)(async () =>
                await VerifyCommand.RunAsync(projectPath, null, null, null, null, false, null, (_, _, _, _, _) => Task.FromResult((0, "")), ct,
                    baselinePath: baselinePath, writeBaselinePath: baselinePath)));

            var verifyWriteBaseline = Path.Combine(root, "verify-baseline.json");
            var verifySarif = Path.Combine(root, "verify.sarif");
            string[]? capturedArgs = null;
            var writeRun = await VerifyCommand.RunAsync(
                projectPath, null, null, null, null, false, null,
                async (_, _, _, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return (0, """{"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}""");
                    }
                    capturedArgs = args;
                    var resultArg = args.Single(static a => a.StartsWith("-p:SharpProofVerifyResultFile=", StringComparison.Ordinal));
                    var target = resultArg["-p:SharpProofVerifyResultFile=".Length..];
                    await File.WriteAllTextAsync(target, WorkerProtocolJson.SerializeResponse(initial), token);
                    return (0, "ok");
                },
                ct,
                sarifPath: verifySarif,
                writeBaselinePath: verifyWriteBaseline);
            Assert.That(writeRun.ExitCode, Is.Zero);
            Assert.That(capturedArgs, Does.Contain("-p:SharpProofVerifyPolicy=warn-on-unknown"));
            Assert.That(capturedArgs, Does.Contain("-p:SharpProofVerifySarifFile=" + Path.GetFullPath(verifySarif)));
            Assert.That(File.Exists(verifyWriteBaseline), Is.True);

            var checkPassRun = await VerifyCommand.RunAsync(
                projectPath, null, null, null, null, false, null,
                async (_, _, _, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return (0, """{"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}""");
                    }
                    var resultArg = args.Single(static a => a.StartsWith("-p:SharpProofVerifyResultFile=", StringComparison.Ordinal));
                    await File.WriteAllTextAsync(resultArg["-p:SharpProofVerifyResultFile=".Length..], WorkerProtocolJson.SerializeResponse(initial), token);
                    return (0, "ok");
                },
                ct,
                baselinePath: verifyWriteBaseline);
            Assert.That(checkPassRun.ExitCode, Is.Zero);

            var checkFailRun = await VerifyCommand.RunAsync(
                projectPath, null, null, null, null, false, null,
                async (_, _, _, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return (0, """{"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}""");
                    }
                    var resultArg = args.Single(static a => a.StartsWith("-p:SharpProofVerifyResultFile=", StringComparison.Ordinal));
                    await File.WriteAllTextAsync(resultArg["-p:SharpProofVerifyResultFile=".Length..], WorkerProtocolJson.SerializeResponse(regressed), token);
                    return (0, "ok");
                },
                ct,
                baselinePath: verifyWriteBaseline);
            Assert.That(checkFailRun.ExitCode, Is.EqualTo(1));

            // Help texts include verify and baseline
            Assert.That(ToolApplication.GetCommandHelp("verify"), Does.Contain("--sarif").And.Contain("--baseline"));
            Assert.That(ToolApplication.GetCommandHelp("baseline"), Does.Contain("--write").And.Contain("--check"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestCase("String", "\"\\u000a\\u000d\\u0009\\u0000\\u0007\\u0008\\u000c\\u000b\\\"\\\\\\u001b\\ud83d\\ude00a\"", "\"\\n\\r\\t\\0\\a\\b\\f\\v\\\"\\\\\\u001b\\ud83d\\ude00a\"")]
    [TestCase("String", "\"bad", "\"bad")]
    [TestCase("String", "\"\\invalid\"", "\"\\invalid\"")]
    [TestCase("Char", "10", "'\\n'")]
    [TestCase("Char", "39", "'\\''")]
    [TestCase("Char", "A", "'A'")]
    [TestCase("Char", "invalid", "invalid")]
    [TestCase("Double", "NaN", "double.NaN")]
    [TestCase("Double", "Infinity", "double.PositiveInfinity")]
    [TestCase("Double", "-Infinity", "double.NegativeInfinity")]
    [TestCase("Double", "1.5", "1.5")]
    [TestCase("Single", "NaN", "float.NaN")]
    [TestCase("Single", "Infinity", "float.PositiveInfinity")]
    [TestCase("Single", "-Infinity", "float.NegativeInfinity")]
    [TestCase("Float", "2.5", "2.5")]
    [TestCase("Integer", "-42", "-42")]
    public void ModelValueFormatterRendersReadableCSharpLiterals(string kind, string raw, string expected)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(expected);
        var formatted = VerificationReport.FormatModelValue(new WorkerModelValue { Variable = "x", Kind = kind, Value = raw });
        Assert.That(formatted, Is.EqualTo(expected));
    }

    private static WorkerVerifyResponse CreateResponse(
        string path,
        (string ClaimId, WorkerClaimOutcome Outcome, WorkerClaimReason Reason, ImmutableArray<WorkerModelValue> Model)[] entries,
        string workerVersion = "1.0.0-test")
    {
        var manifest = new WorkerClaimManifest
        {
            Callables =
            [
                new WorkerCallableManifestEntry
                {
                    CallableId = "M:Counter.Check(System.String,System.Double)",
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [WorkerSelectionReason.DiscoveredPostcondition],
                    Location = new WorkerSourceLocation { Path = path, Line = 5, Column = 5 },
                    ClaimIds = [.. entries.Select(static e => e.ClaimId)]
                }
            ],
            Claims =
            [
                .. entries.Select((e, index) => new WorkerClaimManifestEntry
                {
                    ClaimId = e.ClaimId,
                    CallableId = "M:Counter.Check(System.String,System.Double)",
                    Ordinal = index,
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = new WorkerSourceLocation { Path = path, Line = 10, Column = 9 }
                })
            ]
        };
        WorkerProtocolJson.SealManifest(manifest);
        return new WorkerVerifyResponse
        {
            RequestHash = new('b', 64),
            InputHash = new('a', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            CallableResults =
            [
                new WorkerCallableResult
                {
                    CallableId = "M:Counter.Check(System.String,System.Double)",
                    Coverage = entries.Any(static e => e.Outcome == WorkerClaimOutcome.Unknown)
                        ? WorkerCallableCoverage.Incomplete
                        : WorkerCallableCoverage.Complete,
                    Reason = entries.Any(static e => e.Outcome == WorkerClaimOutcome.Unknown)
                        ? WorkerCallableCoverageReason.SemanticUnknown
                        : WorkerCallableCoverageReason.None
                }
            ],
            ClaimResults =
            [
                .. entries.Select(e => new WorkerClaimResult
                {
                    ClaimId = e.ClaimId,
                    Outcome = e.Outcome,
                    Reason = e.Reason,
                    Model = e.Model,
                    Presentation = new WorkerCallablePresentation
                    {
                        Name = "Counter.Check",
                        ParameterNames = ["text", "amount"]
                    }
                })
            ],
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = workerVersion,
                    ApiSpecVersion = "1.0.0-test"
                },
                Budgets = new WorkerBudgets()
            }
        };
    }
}
