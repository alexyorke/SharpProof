using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OpenSourceReasonTableTests
{
    [Test]
    public async Task ReportCountsAllMethodsInTheManifest()
    {
        var root = RepositoryLayout.FindRoot();
        var corpus = OpenSourceCorpusCatalog.GetCorpusDirectory(root);
        var document = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        var report = OpenSourceReasonTable.Render(
            document,
            await CorpusSnapshotFormat.ReadObservationsAsync(Path.Combine(corpus, "expected.canonical.snapshot"), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(report, Does.Contain($"| **Total** | {document.Methods.Length} |"));
    }

    [Test]
    public async Task EveryMethodIsCountedOnceUnderItsVerdictOrReason()
    {
        var document = await OpenSourceCorpusCatalog.LoadAsync(RepositoryLayout.FindRoot(), TestContext.CurrentContext.CancellationToken);
        var first = document.Methods[0];
        var second = document.Methods[1];
        var advisory = Convert.ToBase64String(
            Encoding.UTF8.GetBytes("SharpProof could not completely analyze selected method 'M': Advisory:Lowering:UnsupportedType")
        );
        ImmutableArray<CorpusObservation> observations =
        [
            new($"{first.Id}.baseline", CorpusVerdict.Proven, AnalyzerSemanticOutcome.Unknown, []),
            new(
                $"{second.Id}.baseline",
                CorpusVerdict.Unknown,
                AnalyzerSemanticOutcome.Abstained,
                [$"SP0047@Warning@a.cs:1:1-1:2@{advisory}", "SP0002@Warning@a.cs:1:1-1:2@eA=="]
            ),
        ];

        var rows = OpenSourceReasonTable.Render(document, observations).Split('\n');
        var silent = document.Methods.Length - 2;

        Assert.That(rows, Has.Some.StartsWith("| Proven | 1 |"));
        Assert.That(rows, Has.Some.StartsWith("| SP0002 + SP0047 `Advisory:Lowering:UnsupportedType` | 1 |"));
        Assert.That(rows, Has.Some.StartsWith($"| Unknown without a diagnostic | {silent} |"));
        Assert.That(rows, Has.Some.StartsWith($"| **Total** | {document.Methods.Length} |"));
    }
}
