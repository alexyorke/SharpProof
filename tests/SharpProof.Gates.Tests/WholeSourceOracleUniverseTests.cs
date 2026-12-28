using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class WholeSourceOracleUniverseTests
{
    [Test]
    public void WholeSourceCoversEverySelectedMethodOfThatSourceOnly()
    {
        var document = OpenSourceCorpusCatalog.Load(RepositoryLayout.FindRoot());
        var selected = document.Methods.Where(static method => method.SourceId == "nodatime")
            .Select(static method => method.DeclarationSha256).ToHashSet(StringComparer.Ordinal);

        var whole = NativeEffectOracleGate.ExpandToWholeSource(document, "nodatime", TestContext.CurrentContext.CancellationToken);

        Assert.That(whole.Methods.Select(static method => method.SourceId), Is.All.EqualTo("nodatime"));
        Assert.That(whole.Files.Select(static file => file.SourceId), Is.All.EqualTo("nodatime"));
        Assert.That(whole.Methods.Select(static method => method.Id), Is.Unique);
        Assert.That(whole.Methods.Select(static method => method.DeclarationSha256), Is.Unique);
        Assert.That(whole.Methods.Length, Is.GreaterThan(selected.Count));
        Assert.That(selected.IsSubsetOf(whole.Methods.Select(static method => method.DeclarationSha256)), Is.True);
    }

    [Test]
    public void UnknownSourceIsRejected()
    {
        var document = OpenSourceCorpusCatalog.Load(RepositoryLayout.FindRoot());

        Assert.Throws<ArgumentException>((Action)(() =>
            NativeEffectOracleGate.ExpandToWholeSource(document, "missing", TestContext.CurrentContext.CancellationToken)));
    }

    [Test]
    public async Task AdaptiveBatchingSplitsOversizedWholeSourceBatchesWithoutLosingMethods()
    {
        var root = RepositoryLayout.FindRoot();
        const string Source = """
            public static class BatchSample
            {
                public static int SafeA(int x) => x;
                public static int SafeB(int x) => x == int.MinValue ? 0 : -x;
                public static int RefutedC(int x) => 10 / x;
                public static int SafeD(int x) => x & 7;
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(Source);
        var rootNode = await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken);
        var methods = rootNode.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Select((method, index) =>
            {
                var span = method.GetLocation().GetLineSpan();
                return new OpenSourceCorpusMethod(
                    $"B{index + 1:D2}",
                    "batch",
                    "sample.cs",
                    span.StartLinePosition.Line + 1,
                    span.EndLinePosition.Line + 1,
                    $"hash-{index + 1}",
                    method.Identifier.ValueText,
                    "effects",
                    CorpusVerdict.Unknown,
                    CorpusSupport.Supported);
            })
            .ToImmutableArray();
        var document = new OpenSourceCorpusDocument(2, [], [new("batch", "sample.cs", "hash", Source)], methods);
        var fullCompilation = OpenSourceCorpusRunner.PrepareExceptionProbe(document, document, TestContext.CurrentContext.CancellationToken);
        var fullDiscovery = new ClaimManifestBuilder(fullCompilation, WorkerFeatureSet.Effects).Build();
        var fullArtifact = CompilerManifestArtifactProducer.Create(
            fullCompilation, root, "net9.0", WorkerFeatureSet.Effects, fullDiscovery,
            WorkerBudgets.DefaultMaximumExpressionDepth, TestContext.CurrentContext.CancellationToken);
        var fullBytes = Encoding.UTF8.GetByteCount(
            CompilerManifestArtifactJson.SerializeProducerValidated(fullArtifact, TestContext.CurrentContext.CancellationToken));

        var singleMethodDoc = document with { Methods = [methods[0]] };
        var singleCompilation = OpenSourceCorpusRunner.PrepareExceptionProbe(singleMethodDoc, document, TestContext.CurrentContext.CancellationToken);
        var singleDiscovery = new ClaimManifestBuilder(singleCompilation, WorkerFeatureSet.Effects).Build();
        var singleArtifact = CompilerManifestArtifactProducer.Create(
            singleCompilation, root, "net9.0", WorkerFeatureSet.Effects, singleDiscovery,
            WorkerBudgets.DefaultMaximumExpressionDepth, TestContext.CurrentContext.CancellationToken);
        var singleBytes = Encoding.UTF8.GetByteCount(
            CompilerManifestArtifactJson.SerializeProducerValidated(singleArtifact, TestContext.CurrentContext.CancellationToken));
        Assert.That(fullBytes, Is.GreaterThan(singleBytes));

        var tightLimit = fullBytes - 1;
        var reports = ImmutableArray.CreateBuilder<NativeEffectOracleReport>();
        await NativeEffectOracleGate.ObserveSourceAdaptiveAsync(
            document,
            document,
            root,
            "adaptive-batch-test",
            document.Methods.Length,
            reports,
            allocations: false,
            purity: false,
            capabilities: false,
            summary: false,
            allowAdaptiveSplit: true,
            maximumManifestBytes: tightLimit,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(reports.Count, Is.GreaterThan(1));
        var rows = reports.SelectMany(static report => report.Rows)
            .OrderBy(static row => row.MethodId, StringComparer.Ordinal)
            .ToImmutableArray();
        Assert.That(rows.Select(static row => row.MethodId), Is.EqualTo(methods.Select(static method => method.Id)));
        Assert.That(rows.Single(static row => row.MethodId == "B01").NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(rows.Single(static row => row.MethodId == "B03").NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(rows.Single(static row => row.MethodId == "B03").RuntimeOracle, Is.EqualTo("Confirmed"));
    }

    [TestCase("1", 4, 1)]
    [TestCase("2", 4, 2)]
    [TestCase("8", 4, 4)]
    [TestCase("", 4, 4)]
    [TestCase("0", 2, 2)]
    [TestCase("invalid", 3, 3)]
    [TestCase("", 16, 4)]
    public void ProcessSolverParallelismRespectsContainerSlotBudget(string configured, int processors, int expected)
    {
        ArgumentNullException.ThrowIfNull(configured);
        Assert.That(
            CorpusExecutionDefaults.ResolveProcessSolverParallelism(configured, processors),
            Is.EqualTo(expected));
    }

    [Test]
    public void ManifestByteLimitExceptionPredicateRecognizesOnlySizeLimitErrors()
    {
        var sizeError = new JsonException("The compiler manifest is 40455591 bytes, which exceeds the 33554432 byte limit (see docs/analysis-limits.md).");
        var otherError = new JsonException("Malformed JSON payload.");

        Assert.That(NativeEffectOracleGate.IsCompilerManifestByteLimitError(sizeError), Is.True);
        Assert.That(NativeEffectOracleGate.IsCompilerManifestByteLimitError(otherError), Is.False);
    }

    [Test]
    public void DefaultCorpusWorkerBudgetsRaiseMethodWallTimeWithoutChangingRlimits()
    {
        var budgets = CorpusExecutionDefaults.ResolveDefaultWorkerBudgets();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(budgets.MethodWallTimeMilliseconds, Is.EqualTo(CorpusExecutionDefaults.DefaultMethodWallTimeMilliseconds));
            Assert.That(budgets.QueryRlimit, Is.EqualTo(WorkerBudgets.DefaultQueryRlimit));
            Assert.That(budgets.MethodRlimit, Is.EqualTo(WorkerBudgets.DefaultMethodRlimit));
        }
    }

    [Test]
    public void EnsureCompleteIncludesDiagnosticsWhenTimeoutResponseHasNoErrors()
    {
        var budgets = CorpusExecutionDefaults.ResolveDefaultWorkerBudgets();
        var response = WorkerResultAssembler.Create(
            WorkerProtocolJson.ComputeSha256(System.Collections.Immutable.ImmutableArray<byte>.Empty),
            WorkerResultAssembler.EmptyManifest(),
            WorkerRunStatus.TimedOut,
            WorkerRunFailureReason.None,
            [],
            [],
            budgets,
            WorkerCacheStatus.Disabled,
            12_345);
        var failure = Assert.Throws<InvalidOperationException>(
            (Action)(() => NativeCorpusVerifier.EnsureComplete(response, budgets)));
        Assert.That(failure!.Message, Does.Contain("\"RunStatus\":\"TimedOut\""));
        Assert.That(failure.Message, Does.Contain("\"MethodWallTimeMilliseconds\":60000"));
    }
}
