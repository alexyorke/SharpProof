using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class LockNullThrowTests
{
    private const string Header =
        "#nullable enable\nusing System;\nusing System.Threading;\nusing SharpProof.Attributes;\n";

    [TestCase("[DoesNotThrow] public static int M(object o) { lock (o) { return 1; } }")]
    [TestCase("[DoesNotThrow] public static void M() { object? o = null; lock (o!) { } }")]
    [TestCase("[DoesNotThrow] public static void M() { Monitor.Enter(null!); }")]
    [TestCase("[DoesNotThrow] public static void M() { Monitor.Exit(null!); }")]
    [TestCase("[DoesNotThrow] public static void M(object o) { Monitor.TryEnter(o); }")]
    [TestCase("[AllowedExceptions(typeof(InvalidOperationException))] public static int M(object o) { lock (o) { return 1; } }")]
    [TestCase("[AllowedExceptions(typeof(InvalidOperationException))] public static void M(object o) { Monitor.TryEnter(o); }")]
    public async Task LockNullThrowContractOutcome(string member)
    {
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [
                CSharpSyntaxTree.ParseText(
                    Header + "public static class C { " + member + " }\n",
                    new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: [Contract.ConditionalSymbol]),
                    "Subject.cs",
                    System.Text.Encoding.UTF8,
                    TestContext.CurrentContext.CancellationToken
                ),
            ],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                new ClaimManifestBuilder(compilation).Build(),
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static c => c.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Falsely proved: {member} ({result.Reason})");
    }

    [TestCase("public static int M(System.Threading.Lock g) { Contract.Ensures(Contract.Result<int>() == 1); lock (g) { return 1; } }")]
    public async Task LockTypeNormalReturnStillProves(string member)
    {
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [
                CSharpSyntaxTree.ParseText(
                    Header + "public static class C { " + member + " }\n",
                    new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: [Contract.ConditionalSymbol]),
                    "Subject.cs",
                    System.Text.Encoding.UTF8,
                    TestContext.CurrentContext.CancellationToken
                ),
            ],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                new ClaimManifestBuilder(compilation).Build(),
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static c => c.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }
}
