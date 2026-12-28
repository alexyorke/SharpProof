using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OrdinarySummaryStringWriteReportTests
{
    [Test]
    public async Task ActualOwnedNonNullStringEntryConfirmsItsStaticWrite()
    {
        const string source =
            "public class SummaryInvocation { public static int Counter; public static void Target([global::SharpProof.Attributes.NonNull] string value) { Counter = 1; } }";
        var compilation = await PrepareAsync(source);
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build();
        var target = discovery.Targets.Values.Single(target => OpenSourceCorpusRunner.CorpusMethodId(target.Declaration) == "sample");

        Assert.That(target.Method.Parameters.Single().Type.SpecialType, Is.EqualTo(SpecialType.System_String));

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            RepositoryLayout.FindRoot(),
            "net9.0",
            WorkerFeatureSet.Effects,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(preparation => preparation.Entry.CallableId == target.Entry.CallableId);
        ContainerNativeLibrary.InstallZ3ResolverRequired(typeof(Microsoft.Z3.Context).Assembly);
        var evidence = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(evidence.Outcome, Is.InstanceOf<RefutedOutcome>());
        Assert.That(evidence.WriteWitness, Is.Not.Null);
        Assert.That(evidence.ExceptionWitness, Is.Null);
        Assert.That(evidence.AllocationWitness, Is.Null);
        Assert.That(evidence.LockWitness, Is.Null);

        var input = evidence.EntryModel[preparation.Total!.Parameters.Single().Entry];

        Assert.That(input.Kind, Is.EqualTo(IrValueKind.String));
        Assert.That(input.String, Is.Not.Null);

        var report = await NativeEffectOracleGate.ObserveAsync(
            compilation,
            ["sample"],
            RepositoryLayout.FindRoot(),
            "summary-write-invocation",
            1,
            summary: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(report.Rows.Single().NativeReason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo("Confirmed"));
        Assert.That(report.Rows.Single().RuntimeChecks, Is.EqualTo(1));
        Assert.That(report.RuntimeWitnesses, Is.EqualTo(1));
        Assert.That(report.RuntimeContradictions, Is.Zero);
        Assert.That(report.Passed, Is.True);
    }

    private static async Task<CSharpCompilation> PrepareAsync(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var root = await CSharpSyntaxTree.ParseText(source).GetRootAsync();
        var declaration = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var span = declaration.GetLocation().GetLineSpan();
        var file = new OpenSourceCorpusFile(
            "fixture",
            "summary-write-invocation.cs",
            OpenSourceCorpusCatalog.ComputeNormalizedSha256(source),
            source
        );
        var method = new OpenSourceCorpusMethod(
            "sample",
            file.SourceId,
            file.Path,
            span.StartLinePosition.Line + 1,
            span.EndLinePosition.Line + 1,
            OpenSourceCorpusCatalog.ComputeNormalizedSha256(OpenSourceCorpusCatalog.GetDeclaration(declaration)),
            "Target",
            "effects",
            CorpusVerdict.Unknown,
            CorpusSupport.Supported
        );
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            new(2, [], [file], [method]),
            TestContext.CurrentContext.CancellationToken,
            summary: true
        );
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        return compilation;
    }
}
