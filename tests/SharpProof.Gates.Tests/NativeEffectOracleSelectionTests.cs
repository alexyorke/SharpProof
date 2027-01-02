using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class NativeEffectOracleSelectionTests
{
    [TestCase(1, false)]
    [TestCase(500, true)]
    public async Task ExplicitLimitPreservesPinnedMethodSelection(int maximumMethods, bool exhaustive)
    {
        var root = RepositoryLayout.FindRoot();
        var document = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        var selected = NativeEffectOracleGate.SelectMethods(document, maximumMethods);
        Assert.That(selected.Methods.Select(method => method.Id), Is.EqualTo(document.Methods.Take(maximumMethods).Select(method => method.Id)));
        if (exhaustive)
        {
            // The default run checks this same document in PinnedUniverseIsExhaustivelyComparedWithoutOracleContradictions.
            Assert.That(selected, Is.SameAs(NativeEffectOracleGate.SelectMethods(document, 0)));
            return;
        }

        var report = await NativeEffectOracleGate.RunAsync(
            root,
            maximumMethods: maximumMethods,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.UniverseMethodCount, Is.EqualTo(document.Methods.Length));
        Assert.That(report.CheckedMethodCount, Is.EqualTo(maximumMethods));
        Assert.That(report.Exhaustive, Is.EqualTo(exhaustive));
        Assert.That(report.Rows.Select(row => row.MethodId), Is.EqualTo(document.Methods.Take(maximumMethods).Select(method => method.Id)));
        Assert.That(report.RuntimeContradictions, Is.Zero);
        Assert.That(report.Passed, Is.True);
    }

    [TestCase("OSS0004")]
    [TestCase("OSS0041")]
    [TestCase("OSS0043")]
    [TestCase("OSS0103")]
    [TestCase("OSS0149")]
    public async Task CorpusMutableMethodsRetainConcreteMutationWitnesses(string methodId)
    {
        ArgumentNullException.ThrowIfNull(methodId);

        await CheckCorpusObservableViolationAsync(methodId);
    }

    [TestCase("OSS0059")]
    [TestCase("OSS0144")]
    public async Task CorpusResourceConstructorsHaveConcreteSynchronizationWitnesses(string methodId)
    {
        ArgumentNullException.ThrowIfNull(methodId);

        await CheckCorpusObservableViolationAsync(methodId);
    }

    [Test]
    public async Task ResourceConstructorWithUnsupportedEntryInitializationRemainsUnknown()
    {
        await CheckCorpusObservableViolationAsync("OSS0139", unknownEntryInitialization: true);
    }

    private static async Task CheckCorpusObservableViolationAsync(string methodId, bool unknownEntryInitialization = false)
    {
        ArgumentNullException.ThrowIfNull(methodId);
        var root = RepositoryLayout.FindRoot();
        var document = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        document = document with { Methods = [.. document.Methods.Where(method => method.Id == methodId)] };
        Assert.That(document.Methods, Has.Length.EqualTo(1));
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            document,
            TestContext.CurrentContext.CancellationToken,
            purity: true
        );
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            root,
            "net9.0",
            WorkerFeatureSet.Effects,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        var validatedArtifact = CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(preparation => preparation.EffectClaims.Length != 0);
        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation)!;
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(candidate, out _, out var failure, TestContext.CurrentContext.CancellationToken),
            Is.True,
            "construction=" + failure + "; blocks=" + candidate.Program.Blocks.Length
        );
        var report = await NativeEffectOracleGate.ObservePreparedAsync(
            compilation,
            [methodId],
            discovery,
            validatedArtifact,
            preparations,
            "selected-prefix-witness",
            200,
            TestContext.CurrentContext.CancellationToken,
            purity: true
        );
        var row = report.Rows.Single();
        if (unknownEntryInitialization)
        {
            Assert.That(preparation.Total!.EffectsCompleteAtEntry, Is.False);
            Assert.That(row.NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(row.NativeReason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
        }
        else
        {
            Assert.That(
                row.NativeOutcome,
                Is.EqualTo(WorkerClaimOutcome.Refuted),
                row.NativeReason + "; total=" + row.HasTotalBody + "; abstraction=" + row.HasBodyAbstraction
            );
        }
        Assert.That(report.Passed, Is.True);
    }

    [TestCase(-1)]
    [TestCase(501)]
    public async Task LimitsOutsidePinnedUniverseAreRejected(int maximumMethods)
    {
        await Assert.ThatAsync(
            () =>
                NativeEffectOracleGate.RunAsync(
                    RepositoryLayout.FindRoot(),
                    maximumMethods: maximumMethods,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo(nameof(maximumMethods))
        );
    }
}
