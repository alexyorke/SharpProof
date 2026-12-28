using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Tool;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool.Test;

[TestFixture]
public sealed class DeveloperErgonomicsTests
{
    [Test]
    public async Task ExpectTestCommandUsesValidatedRetainedResultsAndOnlyWritesOnAcceptance()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var directory = Directory.CreateTempSubdirectory("sharpproof-expect-");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        try
        {
            var path = Path.Combine(directory.FullName, "result.json");
            var test = Path.Combine(directory.FullName, "Tests.cs");
            await File.WriteAllTextAsync(path, WorkerProtocolJson.SerializeResponse(ToolApplicationTests.CreateResponse()), cancellation);
            const string original = "public class Existing {}";
            await File.WriteAllTextAsync(test, original, cancellation);
            string[] args = ["expect-test", "--result", path, "--output", test, "--claim", "claim.0"];
            async Task<int> Run(string[] command)
            {
                ArgumentNullException.ThrowIfNull(command);
                return await ToolApplication.RunAsync([.. command], output, error,
                    static _ => throw new AssertionException("Unexpected SDK discovery."), cancellation);
            }
            Assert.That(await Run(args), Is.EqualTo(1), error.ToString());
            Assert.That(output.ToString(), Does.Contain("+ // Unknown UnsupportedBody"));
            Assert.That(await File.ReadAllTextAsync(test, cancellation), Is.EqualTo(original));
            Assert.That(await Run([.. args, "--accept"]), Is.Zero, error.ToString());
            var accepted = await File.ReadAllTextAsync(test, cancellation);
            Assert.That(accepted, Does.Contain(original).And.Contain("claim.0"));
            Assert.That(await Run(args), Is.Zero, error.ToString());
            Assert.That(await File.ReadAllTextAsync(test, cancellation), Is.EqualTo(accepted));
            Assert.That(await Run(["mcp"]), Is.EqualTo(2));
        }
        finally
        { directory.Delete(recursive: true); }
    }

    [Test]
    public void ExplainDistinguishesTightGrowthFromAnUnresolvedLimit()
    {
        var response = CreateSampleResponse();
        var unresolved = response.ClaimResults[0] with
        {
            Outcome = WorkerClaimOutcome.Unknown,
            Reason = WorkerClaimReason.UnsupportedBody,
            ResourceBound = new() { UnknownReason = "IndependentInputs" }
        };
        var resolved = response.ClaimResults[1] with
        {
            ResourceBound = new()
            {
                Asymptotic = new()
                {
                    InputName = "length",
                    UpperBound = "O(n)",
                    Lower = new() { LowerBound = "Omega(n)", TightBound = "Theta(n)" }
                }
            }
        };
        var explanation = CommandPresentation.CreateExplain(response with { ClaimResults = [unresolved, resolved] }, null, 0, "Growth");
        var details = explanation.Outcomes.SelectMany(static item => item.Details).ToArray();
        Assert.That(details.Single(static d => d.Name == "resourceUnknownReason").Value, Is.EqualTo("IndependentInputs"));
        Assert.That(details.Single(static d => d.Name == "growthInput").Value, Is.EqualTo("length"));
        Assert.That(details.Single(static d => d.Name == "growthUpper").Value, Is.EqualTo("O(n)"));
        Assert.That(details.Single(static d => d.Name == "growthLower").Value, Is.EqualTo("Omega(n)"));
        Assert.That(details.Single(static d => d.Name == "growthTight").Value, Is.EqualTo("Theta(n)"));
    }

    [Test]
    public async Task PlaybackRejectsDamagedOrConcurrentlyChangedTestSources()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        try
        {
            await File.WriteAllTextAsync(path, "class {", cancellation);
            Assert.ThrowsAsync<InvalidOperationException>((Func<Task>)(() => NUnitExporter.InsertPlaybackAsync(path, "a", "class C {}", cancellation)));
            const string edited = "class Edited {}";
            await File.WriteAllTextAsync(path, edited, cancellation);
            Assert.ThrowsAsync<InvalidOperationException>((Func<Task>)(() => NUnitExporter.InsertPlaybackAsync(path, "a", "class {", cancellation)));
            Assert.ThrowsAsync<IOException>((Func<Task>)(() => NUnitExporter.ReplaceTestSourceAsync(path, [], "class Lost {}", cancellation)));
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(edited));
            await File.WriteAllTextAsync(path, new string(' ', 4 * 1024 * 1024 + 1), cancellation);
            Assert.ThrowsAsync<IOException>((Func<Task>)(() => NUnitExporter.InsertPlaybackAsync(path, "a", "class C {}", cancellation)));
        }
        finally
        { File.Delete(path); }
    }

    [Test]
    public async Task InlineEvidenceChangesRequireExplicitAcceptance()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        const string original = "namespace Tests;\r\npublic class Existing {}\r\n";
        var proven = new WorkerClaimResult { ClaimId = "a", Outcome = WorkerClaimOutcome.Proven, ProofCore = ["edge:1"] };
        var refuted = new WorkerClaimResult
        {
            ClaimId = "a",
            Outcome = WorkerClaimOutcome.Refuted,
            Model = [new WorkerModelValue { Variable = "x", Kind = "int", Value = "-1" }]
        };
        try
        {
            await File.WriteAllTextAsync(path, original, cancellation);
            Assert.That(await ExpectTest.CompareAsync(path, proven, false, cancellation), Does.Contain("+ // proof"));
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(original));
            Assert.That(await ExpectTest.CompareAsync(path, proven, true, cancellation), Is.Null);
            var accepted = await File.ReadAllTextAsync(path, cancellation);
            Assert.That(accepted, Does.StartWith(original).And.Contain("edge:1"));
            Assert.That(await ExpectTest.CompareAsync(path, proven, false, cancellation), Is.Null);
            var difference = await ExpectTest.CompareAsync(path, refuted, false, cancellation);
            Assert.That(difference, Does.Contain("- // proof").And.Contain("+ // input").And.Contain("-1"));
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(accepted));
            await ExpectTest.CompareAsync(path, refuted, true, cancellation);
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Does.StartWith(original).And.Contain("-1").And.Not.Contain("edge:1"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task InlineEvidencePreservesProofDetailsAndRejectsDamagedBlocks()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var claim = new WorkerClaimResult
        {
            ClaimId = "resource",
            Assumptions = [new() { Id = "a", Kind = WorkerAssumptionKind.UserAssume, Used = true }],
            ResourceBound = new(),
            EffectWitness = new() { Kind = "write", Detail = "field" }
        };
        try
        {
            Assert.ThrowsAsync<IOException>((Func<Task>)(() => ExpectTest.CompareAsync(path, claim, true, cancellation)));
            await File.WriteAllTextAsync(path, "class C {}\n", cancellation);
            await ExpectTest.CompareAsync(path, claim, true, cancellation);
            var accepted = await File.ReadAllTextAsync(path, cancellation);
            Assert.That(accepted, Does.Contain("// assumption ").And.Contain("// effect ").And.Contain("// resource "));
            foreach (var damaged in new[]
            {
                accepted + accepted,
                accepted.Replace("// effect ", "int value = 0; // ", StringComparison.Ordinal),
                "/*\n" + accepted + "*/\n"
            })
            {
                await File.WriteAllTextAsync(path, damaged, cancellation);
                Assert.ThrowsAsync<InvalidOperationException>((Func<Task>)(() =>
                    ExpectTest.CompareAsync(path, claim with { Outcome = WorkerClaimOutcome.Refuted }, true, cancellation)));
                Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(damaged));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task DiagnosticServerHandlesInvalidRequestsAndReturnsStructuredEvidence()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        Assert.That(await DiagnosticMcpServer.RunAsync(["mcp"], TextReader.Null, output, error, cancellation), Is.EqualTo(2));
        try
        {
            await File.WriteAllTextAsync(path, WorkerProtocolJson.SerializeResponse(ToolApplicationTests.CreateResponse()), cancellation);
            using var input = new StringReader("""
                {
                []
                {"jsonrpc":"2.0","id":false,"method":"ping"}
                {"jsonrpc":"2.0","id":1,"method":"unsupported"}
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"other"}}
                {"jsonrpc":"2.0","id":3,"method":"tools/list"}
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"explain","arguments":{"claim":"claim.0"}}}
                {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"verify"}}
                """);
            Assert.That(await DiagnosticMcpServer.RunAsync(["mcp", "--result", path, "--project", path + ".csproj"],
                input, output, error, cancellation), Is.Zero);
            var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.That(responses, Has.Length.EqualTo(8));
            var expected = new[] { -32700, -32600, -32600, -32601, -32602 };
            for (var i = 0; i < expected.Length; i++)
            {
                using var response = System.Text.Json.JsonDocument.Parse(responses[i]);
                Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(expected[i]));
            }
            using var list = System.Text.Json.JsonDocument.Parse(responses[5]);
            Assert.That(list.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength(), Is.EqualTo(2));
            using var explain = System.Text.Json.JsonDocument.Parse(responses[6]);
            var result = explain.RootElement.GetProperty("result");
            Assert.That(result.GetProperty("isError").GetBoolean(), Is.False);
            Assert.That(result.GetProperty("structuredContent").GetRawText(), Does.Contain("claim.0"));
            using var verify = System.Text.Json.JsonDocument.Parse(responses[7]);
            Assert.That(verify.RootElement.GetProperty("result").GetProperty("isError").GetBoolean(), Is.True);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void UnknownScalarSamplesHaveStableInputsAndAReplayableFailureMessage()
    {
        var source = NUnitExporter.RenderPropertySource("c1", ["int", "bool"], "int",
            "SharpProofConsumer::M.F(_argument0, _argument1)", "unchecked", "_sharpProofResult >= 0");
        Assert.That(CSharpSyntaxTree.ParseText(source).GetDiagnostics(), Is.Empty);
        Assert.That(source, Does.Contain("Random(1729)").And.Contain("int.MinValue").And.Contain("sample {_sample}"));
    }

    [Test]
    public async Task DiagnosticServerRespondsOnlyToRequestsAndScopesToolsToConfiguredInputs()
    {
        using var input = new StringReader("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":"list","method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"explain","arguments":{"result":"other.json"}}}
            {"jsonrpc":"2.0","id":4,"method":"ping"}
            """);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var exit = await DiagnosticMcpServer.RunAsync(["mcp", "--result", "result.json"], input, output,
            TextWriter.Null, TestContext.CurrentContext.CancellationToken);
        Assert.That(exit, Is.Zero);
        var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(responses, Has.Length.EqualTo(4));
        using var tools = System.Text.Json.JsonDocument.Parse(responses[1]);
        Assert.That(tools.RootElement.GetProperty("id").GetString(), Is.EqualTo("list"));
        Assert.That(tools.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength(), Is.EqualTo(1));
        using var error = System.Text.Json.JsonDocument.Parse(responses[2]);
        Assert.That(error.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
    }

    [Test]
    public async Task InPlacePlaybackPreservesUserTextAndRejectsConflictingEdits()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cs");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var existing = "namespace Tests;\r\npublic class Existing {}\r\n";
        var source = NUnitExporter.RenderRegressionSource("c1", ["        int _argument0 = 1;"], "int",
            "SharpProofConsumer::M.F(_argument0)", "checked", "_sharpProofResult > 0", RegressionTestFramework.NUnit);
        try
        {
            await File.WriteAllTextAsync(path, existing, cancellation);
            await NUnitExporter.InsertPlaybackAsync(path, "c1", source, cancellation);
            var updated = await File.ReadAllTextAsync(path, cancellation);
            Assert.That(updated, Does.StartWith(existing).And.Contain("global::M.F").And.Not.Contain("extern alias"));
            await NUnitExporter.InsertPlaybackAsync(path, "c1", source, cancellation);
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(updated));
            var edited = updated.Replace("_argument0 = 1", "_argument0 = 2", StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, edited, cancellation);
            Assert.ThrowsAsync<InvalidOperationException>((Func<Task>)(() => NUnitExporter.InsertPlaybackAsync(path, "c1", source, cancellation)));
            Assert.That(await File.ReadAllTextAsync(path, cancellation), Is.EqualTo(edited));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("checked")]
    [TestCase("unchecked")]
    public void ScalarExportRetainsTheOverflowContextInsideParentheses(string context)
    {
        ArgumentException.ThrowIfNullOrEmpty(context);
        var tree = CSharpSyntaxTree.ParseText("class Api { int Run(int value) { return (" + context + "((value + 1))); } }");
        var compilation = CSharpCompilation.Create("Api", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var model = compilation.GetSemanticModel(tree);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var rewriter = new NUnitExporter.ScalarContractRewriter(model, model.GetDeclaredSymbol(method)!);
        var expression = method.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;
        Assert.That(rewriter.Rewrite(expression), Does.StartWith(context + "(_argument0 + "));
    }

    [Test]
    public void CommandOptionsSupportsInlineValuesShortAliasesAndTypoSuggestions()
    {
        var parsed = CommandOptions.Parse(["explain", "-r", "a.json", "--format=json", "-c", "claim-1", "-m", "Midpoint", "--only-failures"]);
        Assert.That(parsed.Get("result"), Is.EqualTo("a.json"));
        Assert.That(parsed.Get("format"), Is.EqualTo("json"));
        Assert.That(parsed.Get("claim"), Is.EqualTo("claim-1"));
        Assert.That(parsed.Get("method"), Is.EqualTo("Midpoint"));
        Assert.That(parsed.Has("only-failures"), Is.True);

        var shortProjectAndOutput = CommandOptions.Parse(["export-test", "-p", "App.csproj", "-o", "out", "-f", "markdown"]);
        Assert.That(shortProjectAndOutput.Get("project"), Is.EqualTo("App.csproj"));
        Assert.That(shortProjectAndOutput.Get("output"), Is.EqualTo("out"));
        Assert.That(shortProjectAndOutput.Get("format"), Is.EqualTo("markdown"));

        var switchWithValue = Assert.Throws<ArgumentException>((Action)(() => CommandOptions.Parse(["init", "--apply=true"])));
        Assert.That(switchWithValue!.Message, Does.Contain("does not take a value"));

        var emptyInline = Assert.Throws<ArgumentException>((Action)(() => CommandOptions.Parse(["init", "--project="])));
        Assert.That(emptyInline!.Message, Does.Contain("Missing value for --project"));

        var typoOptions = CommandOptions.Parse(["doctor", "--formta", "json"]);
        var typo = Assert.Throws<ArgumentException>((Action)(() => typoOptions.Allow("project", "verification", "format")));
        Assert.That(typo!.Message, Does.Contain("Unknown option --formta").And.Contain("Did you mean --format?"));
    }

    [Test]
    public void DiscoverUniqueResultPathFindsArtifactsOrObjOrReportsAmbiguity()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-discover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var missing = Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.DiscoverUniqueResultPath(root)));
            Assert.That(missing!.Message, Does.Contain("Required option --result"));

            var objResult = Path.Combine(root, "obj", "Debug", "net10.0", "SharpProof", "result.json");
            Directory.CreateDirectory(Path.GetDirectoryName(objResult)!);
            File.WriteAllText(objResult, "{}");
            Assert.That(DeveloperCommands.DiscoverUniqueResultPath(root), Is.EqualTo(objResult));

            var artifactResult = Path.Combine(root, "artifacts", "sharpproof", "result.json");
            Directory.CreateDirectory(Path.GetDirectoryName(artifactResult)!);
            File.WriteAllText(artifactResult, "{}");
            var multiple = Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.DiscoverUniqueResultPath(root)));
            Assert.That(multiple!.Message, Does.Contain("Multiple result.json files were found"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ExplicitBlankMethodFilterIsRejected()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var exit = await DeveloperCommands.RunAsync(["explain", "--result", "missing.json", "--method", " "],
            output, error, TestContext.CurrentContext.CancellationToken);
        Assert.That(exit, Is.EqualTo(2));
        Assert.That(error.ToString(), Does.Contain("--method"));
    }

    [TestCase("1")]
    [TestCase("unknown,+1")]
    [TestCase(" ")]
    public void OutcomeFiltersMustNameAnOutcome(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        Assert.Throws<ArgumentException>((Action)(() => ExplainFilter.ParseOutcomes(raw, onlyFailures: false)));
    }

    [Test]
    public void ExplainFilterAndVerificationReportFilterByOutcomeAndMethod()
    {
        var conflict = Assert.Throws<ArgumentException>((Action)(() => ExplainFilter.ParseOutcomes("refuted", onlyFailures: true)));
        Assert.That(conflict!.Message, Does.Contain("Cannot combine --only-failures with --outcome"));

        var invalid = Assert.Throws<ArgumentException>((Action)(() => ExplainFilter.ParseOutcomes("bogus", onlyFailures: false)));
        Assert.That(invalid!.Message, Does.Contain("proven, refuted, or unknown"));

        Assert.That(ExplainFilter.ParseOutcomes(null, onlyFailures: false), Is.Empty);
        Assert.That(ExplainFilter.ParseOutcomes(null, onlyFailures: true), Is.EquivalentTo([WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Unknown]));
        Assert.That(ExplainFilter.ParseOutcomes("proven, refuted", onlyFailures: false), Is.EquivalentTo([WorkerClaimOutcome.Proven, WorkerClaimOutcome.Refuted]));

        var response = CreateSampleResponse();
        var filter = new ExplainFilter(Outcomes: [WorkerClaimOutcome.Refuted], MethodFilter: "Midpoint");
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        VerificationReport.Write(writer, response, filter);
        var rendered = writer.ToString();
        Assert.That(rendered, Does.Contain("Filter: showing 1 of 2 claims."));
        Assert.That(rendered, Does.Contain("claim-refuted"));
        Assert.That(rendered, Does.Not.Contain("claim-proven"));

        var presentation = CommandPresentation.CreateExplainFiltered(response, filter, 0, rendered);
        Assert.That(presentation.Outcomes.Count(static o => o.Kind == "claim"), Is.EqualTo(1));
        Assert.That(presentation.Outcomes.Single(static o => o.Kind == "claim").Id, Is.EqualTo("claim-refuted"));

        using var claimWriter = new StringWriter(CultureInfo.InvariantCulture);
        VerificationReport.Write(claimWriter, response, "claim-refuted");
        Assert.That(claimWriter.ToString(), Does.Contain("claim-refuted").And.Not.Contain("claim-proven"));

        Assert.Throws<ArgumentException>((Action)(() => VerificationReport.Write(claimWriter, response, "missing-claim")));
        Assert.Throws<ArgumentException>((Action)(() => CommandPresentation.CreateExplainFiltered(response, new ExplainFilter(ClaimId: "missing-claim"), 0, string.Empty)));

        using var noMatchWriter = new StringWriter(CultureInfo.InvariantCulture);
        VerificationReport.Write(noMatchWriter, response, new ExplainFilter(MethodFilter: "DoesNotExist"));
        Assert.That(noMatchWriter.ToString(), Does.Contain("Filter: showing 0 of 2 claims."));
    }

    [Test]
    public void ExportMethodCannotSelectAnUnrelatedClaimBySignatureType()
    {
        var response = CreateSampleResponse();
        var error = Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.ResolveExportClaimId(response, null, "Int32")));
        Assert.That(error!.Message, Does.Contain("No refuted claim matched"));
        Assert.That(DeveloperCommands.ResolveExportClaimId(response, null, "search.mid"), Is.EqualTo("claim-refuted"));
    }

    [TestCase("M:Example.Search.Find(System.Int32)~System.Boolean", "Int32")]
    [TestCase("M:Example.Search.Find~System.Boolean", "Boolean")]
    [TestCase("M:Search.Find", "M")]
    public void ExplainMethodMatchesTheQualifiedNameWithoutPresentation(string callableId, string unrelated)
    {
        ArgumentException.ThrowIfNullOrEmpty(callableId);
        ArgumentException.ThrowIfNullOrEmpty(unrelated);
        var claim = new WorkerClaimManifestEntry { CallableId = callableId };
        var result = new WorkerClaimResult();
        Assert.That(new ExplainFilter(MethodFilter: unrelated).Matches(claim, result), Is.False);
        Assert.That(new ExplainFilter(MethodFilter: "search.fin").Matches(claim, result), Is.True);
        Assert.That(new ExplainFilter(MethodFilter: callableId).Matches(claim, result), Is.True);
    }

    [Test]
    public void ExplainMethodUsesPresentationForOpaqueCallableIds()
    {
        var claim = new WorkerClaimManifestEntry { CallableId = "spm1:" + new string('a', 64) };
        var result = new WorkerClaimResult { Presentation = new() { Name = "Search.Find" } };
        Assert.That(new ExplainFilter(MethodFilter: "find").Matches(claim, result), Is.True);
        Assert.That(new ExplainFilter(MethodFilter: "aaaa").Matches(claim, result), Is.False);
    }

    [Test]
    public void ExportClaimResolutionAndMultiFrameworkRenderingWork()
    {
        var response = CreateSampleResponse();
        Assert.That(DeveloperCommands.ResolveExportClaimId(response, "claim-refuted", null), Is.EqualTo("claim-refuted"));
        Assert.That(DeveloperCommands.ResolveExportClaimId(response, null, "Midpoint"), Is.EqualTo("claim-refuted"));
        Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.ResolveExportClaimId(response, "claim-refuted", "Midpoint")));
        Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.ResolveExportClaimId(response, null, null)));
        Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.ResolveExportClaimId(response, null, "NonExistent")));

        // Multiple refuted claims matching --method should report ambiguity
        var twoRefuted = response with
        {
            ClaimResults = [.. response.ClaimResults.Select(static c => c with { Outcome = WorkerClaimOutcome.Refuted })]
        };
        var ambiguous = Assert.Throws<ArgumentException>((Action)(() => DeveloperCommands.ResolveExportClaimId(twoRefuted, null, "Search")));
        Assert.That(ambiguous!.Message, Does.Contain("Multiple refuted claims matched"));

        Assert.That(NUnitExporter.ParseTestFramework(null), Is.EqualTo(RegressionTestFramework.NUnit));
        Assert.That(NUnitExporter.ParseTestFramework("nunit"), Is.EqualTo(RegressionTestFramework.NUnit));
        Assert.That(NUnitExporter.ParseTestFramework("xunit"), Is.EqualTo(RegressionTestFramework.XUnit));
        Assert.That(NUnitExporter.ParseTestFramework("mstest"), Is.EqualTo(RegressionTestFramework.MSTest));
        Assert.Throws<ArgumentException>((Action)(() => NUnitExporter.ParseTestFramework("invalid")));

        Assert.That(NUnitExporter.FormatFrameworkLabel(RegressionTestFramework.NUnit), Is.EqualTo("NUnit"));
        Assert.That(NUnitExporter.FormatFrameworkLabel(RegressionTestFramework.XUnit), Is.EqualTo("xUnit"));
        Assert.That(NUnitExporter.FormatFrameworkLabel(RegressionTestFramework.MSTest), Is.EqualTo("MSTest"));

        Assert.That(NUnitExporter.ResolveTestHostTargetFramework("netstandard2.0"), Is.EqualTo("net8.0"));
        Assert.That(NUnitExporter.ResolveTestHostTargetFramework("net6.0"), Is.EqualTo("net8.0"));
        Assert.That(NUnitExporter.ResolveTestHostTargetFramework("net9.0"), Is.EqualTo("net9.0"));
        Assert.That(NUnitExporter.ResolveTestHostTargetFramework("net10.0"), Is.EqualTo("net10.0"));
        Assert.That(NUnitExporter.ResolveTestHostTargetFramework("net48"), Is.EqualTo("net48"));
        Assert.Throws<InvalidOperationException>((Action)(() => NUnitExporter.ResolveTestHostTargetFramework("netcoreapp3.1")));

        var nunitSource = NUnitExporter.RenderRegressionSource("c1", ["        int _argument0 = 1;"], "int", "M.F(_argument0)", "checked", "_sharpProofResult > 0", RegressionTestFramework.NUnit);
        var xunitSource = NUnitExporter.RenderRegressionSource("c1", ["        int _argument0 = 1;"], "int", "M.F(_argument0)", "checked", "_sharpProofResult > 0", RegressionTestFramework.XUnit);
        var mstestSource = NUnitExporter.RenderRegressionSource("c1", ["        int _argument0 = 1;"], "int", "M.F(_argument0)", "checked", "_sharpProofResult > 0", RegressionTestFramework.MSTest);
        Assert.That(nunitSource, Does.Contain("[global::NUnit.Framework.TestFixture]").And.Contain("global::NUnit.Framework.Assert.That("));
        Assert.That(xunitSource, Does.Contain("[global::Xunit.Fact]").And.Contain("global::Xunit.Assert.True("));
        Assert.That(mstestSource, Does.Contain("[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestClass]").And.Contain("global::Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue("));

        Assert.That(NUnitExporter.FrameworkPackages(RegressionTestFramework.NUnit).Select(static e => (string?)e.Attribute("Include")), Is.EquivalentTo(["NUnit", "NUnit3TestAdapter"]));
        Assert.That(NUnitExporter.FrameworkPackages(RegressionTestFramework.XUnit).Select(static e => (string?)e.Attribute("Include")), Is.EquivalentTo(["xunit", "xunit.runner.visualstudio"]));
        Assert.That(NUnitExporter.FrameworkPackages(RegressionTestFramework.MSTest).Select(static e => (string?)e.Attribute("Include")), Is.EquivalentTo(["MSTest.TestFramework", "MSTest.TestAdapter"]));
    }

    [Test]
    public async Task InitLocalFeedAddsLocalSourceAndRejectsMissingDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-localfeed-" + Guid.NewGuid().ToString("N"));
        var feedDir = Path.Combine(root, "feed");
        var projectDir = Path.Combine(root, "app");
        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(projectDir);
        var projectPath = Path.Combine(projectDir, "App.csproj");
        await File.WriteAllTextAsync(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", TestContext.CurrentContext.CancellationToken);
        try
        {
            var missing = Assert.ThrowsAsync<ArgumentException>(new Func<Task>(async () =>
            {
                _ = await SetupInitializer.InitializeAsync(projectPath, "portable", false, null, Path.Combine(root, "missing"), TestContext.CurrentContext.CancellationToken);
            }));
            Assert.That(missing!.Message, Does.Contain("--local-feed"));

            var result = await SetupInitializer.InitializeAsync(projectPath, "portable", true, null, feedDir, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Files.Any(static f => f.Path.EndsWith("NuGet.Config", StringComparison.OrdinalIgnoreCase)), Is.True);
            var nugetConfig = await File.ReadAllTextAsync(Path.Combine(projectDir, "NuGet.Config"), TestContext.CurrentContext.CancellationToken);
            Assert.That(nugetConfig, Does.Contain("SharpProofLocal").And.Contain(feedDir));

            var otherFeed = Path.Combine(root, "other-feed");
            Directory.CreateDirectory(otherFeed);
            Assert.ThrowsAsync<InvalidOperationException>(new Func<Task>(async () =>
            {
                _ = await SetupInitializer.InitializeAsync(projectPath, "portable", false, null, otherFeed, TestContext.CurrentContext.CancellationToken);
            }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static WorkerVerifyResponse CreateSampleResponse()
    {
        var location = new WorkerSourceLocation { Path = "Search.cs", Line = 10, Column = 5, Start = 100, Length = 20 };
        var midpointId = "M:Search.Midpoint(System.Int32,System.Int32)~System.Int32";
        var okId = "M:Search.Ok(System.Int32)~System.Int32";
        var manifest = new WorkerClaimManifest
        {
            Callables =
            [
                new()
                {
                    CallableId = midpointId,
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [WorkerSelectionReason.DiscoveredPostcondition],
                    ClaimIds = ["claim-refuted"],
                    Location = location
                },
                new()
                {
                    CallableId = okId,
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [WorkerSelectionReason.DiscoveredPostcondition],
                    ClaimIds = ["claim-proven"],
                    Location = location
                }
            ],
            Claims =
            [
                new()
                {
                    ClaimId = "claim-refuted",
                    CallableId = midpointId,
                    Ordinal = 0,
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = location
                },
                new()
                {
                    ClaimId = "claim-proven",
                    CallableId = okId,
                    Ordinal = 0,
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = location
                }
            ]
        };
        WorkerProtocolJson.SealManifest(manifest);
        return new WorkerVerifyResponse
        {
            RequestHash = "req-hash",
            InputHash = "in-hash",
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            Manifest = manifest,
            CallableResults =
            [
                new() { CallableId = midpointId, Coverage = WorkerCallableCoverage.Complete, Reason = WorkerCallableCoverageReason.None },
                new() { CallableId = okId, Coverage = WorkerCallableCoverage.Complete, Reason = WorkerCallableCoverageReason.None }
            ],
            ClaimResults =
            [
                new()
                {
                    ClaimId = "claim-refuted",
                    Outcome = WorkerClaimOutcome.Refuted,
                    Reason = WorkerClaimReason.None,
                    Vacuity = WorkerVacuityKind.None,
                    Presentation = new() { Name = "Search.Midpoint", ParameterNames = ["low", "high"] }
                },
                new()
                {
                    ClaimId = "claim-proven",
                    Outcome = WorkerClaimOutcome.Proven,
                    Reason = WorkerClaimReason.None,
                    Vacuity = WorkerVacuityKind.None,
                    Presentation = new() { Name = "Search.Ok", ParameterNames = ["x"] }
                }
            ],
            Summary = new()
            {
                CacheStatus = WorkerCacheStatus.Miss,
                ElapsedMilliseconds = 12
            }
        };
    }
}
