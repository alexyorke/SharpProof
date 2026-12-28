using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Host;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class NativeRawEffectWitnessAdmissionTests
{
    [TestCase("exception")]
    [TestCase("allocation")]
    [TestCase("purity")]
    [TestCase("capabilities")]
    [TestCase("summary")]
    public async Task RealEffectWitnessPassesAndRealEntryCounterexampleIsRejected(string mode)
    {
        var allocations = mode == "allocation";
        var purity = mode == "purity";
        var capabilities = mode == "capabilities";
        var summary = mode == "summary";
        var body = mode switch
        {
            "exception" => "return 10 / x;",
            "allocation" => "new object(); return x;",
            "purity" or "capabilities" => "object gate = new object(); lock (gate) { x++; } return x;",
            "summary" => "Counter = 1; return x;",
            _ => throw new AssertionException("Unknown declared test mode."),
        };
        var source = "public static class C { public static int Counter; public static int Target(int x) { " + body + " } }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var declaration = (await tree.GetRootAsync()).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var span = declaration.GetLocation().GetLineSpan();
        var file = new OpenSourceCorpusFile(
            "fixture",
            "raw-effect-witness.cs",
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
            allocations,
            purity,
            capabilities,
            summary
        );

        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);

        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build();
        var target = discovery.Targets.Values.Single();

        Assert.That(target.Method.ContainingAssembly, Is.SameAs(compilation.Assembly));

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            RepositoryLayout.FindRoot(),
            "net9.0",
            WorkerFeatureSet.Effects,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single();

        Assert.That(preparation.Entry.CallableId, Is.EqualTo(target.Entry.CallableId));

        var claim = preparation.EffectClaims.Single();
        var budgets = new WorkerBudgets();
        ContainerNativeLibrary.InstallZ3ResolverRequired(typeof(Microsoft.Z3.Context).Assembly);
        var evidence =
            summary
                ? await NativeEffectSiteVerifier.VerifyEffectContractAsync(
                    preparation,
                    budgets,
                    TestContext.CurrentContext.CancellationToken
                )
            : capabilities
                ? await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(preparation, budgets, TestContext.CurrentContext.CancellationToken)
            : purity ? await NativeEffectSiteVerifier.VerifyPurityAsync(preparation, budgets, TestContext.CurrentContext.CancellationToken)
            : allocations ? await NativeEffectSiteVerifier.VerifyAsync(preparation, budgets, TestContext.CurrentContext.CancellationToken)
            : (await NativeExceptionEffectVerifier.VerifyClaimsAsync(preparation, budgets, TestContext.CurrentContext.CancellationToken))[
                claim.ClaimId
            ];

        Assert.That(evidence.Outcome, Is.InstanceOf<RefutedOutcome>());
        Assert.That(evidence.Reason, Is.EqualTo(WorkerClaimReason.None));
        if (summary)
        {
            Assert.That(evidence.WriteWitness, Is.Not.Null);
        }
        else if (capabilities || purity)
        {
            Assert.That(evidence.LockWitness, Is.Not.Null);
        }
        else if (allocations)
        {
            Assert.That(evidence.AllocationWitness, Is.Not.Null);
        }
        else
        {
            Assert.That(evidence.ExceptionWitness, Is.Not.Null);
        }
        Action admitEffect = () =>
            NativeEffectOracleGate.RequireReplayValidatedWitness(evidence, allocations, purity, capabilities, summary);

        Assert.DoesNotThrow(admitEffect);

        // This is a genuine entry-feasibility VC counterexample, not effect
        // evidence. The raw admission boundary must reject its missing family.
        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!, budgets.QueryRlimit, budgets.MethodRlimit);
        var entry = await solver.VerifyEntryAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(entry.Outcome, Is.InstanceOf<RefutedOutcome>());
        Assert.That(entry.Reason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(entry.ExceptionWitness, Is.Null);
        Assert.That(entry.AllocationWitness, Is.Null);
        Assert.That(entry.WriteWitness, Is.Null);
        Assert.That(entry.LockWitness, Is.Null);

        Action rejectEntry = () => NativeEffectOracleGate.RequireReplayValidatedWitness(entry, allocations, purity, capabilities, summary);

        var rejected = Assert.Throws<InvalidDataException>(rejectEntry);
        Assert.That(rejected!.Message, Is.EqualTo("A native effect refutation has no replay-validated witness."));
    }
}
