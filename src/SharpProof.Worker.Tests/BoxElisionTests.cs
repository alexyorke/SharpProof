using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The compiler emits no `box` for a boxing conversion whose value nothing
// reads, so ZeroAllocations is not refuted for one.
[TestFixture]
public sealed class BoxElisionTests
{
    [TestCase("_ = (object)x;")]
    [TestCase("object o = x;")]
    [TestCase("object o = x; o = x;")]
    [TestCase("var b = (object)x == null;")]
    [TestCase("IComparable c = x;")]
    [TestCase("object o = x > 0 ? (object)x : null;")]
    [TestCase("_ = (object)n;")]
    public async Task ABoxTheCompilerMayDropIsNotRefuted(string body)
    {
        var claim = await SingleAsync(
            "public static class C { [ZeroAllocations] public static void M(int x, int? n) { " + body + " } }",
            OptimizationLevel.Release
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    // A Debug build keeps the local, and so the box.
    [Test]
    public async Task ABoxInAnUnreadDebugLocalAllocates()
    {
        var claim = await SingleAsync("public static class C { [ZeroAllocations] public static void M(int x) { object o = x; } }");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("object o = x; return o;")]
    [TestCase("return (object)x;")]
    public async Task ABoxThatIsReadAllocates(string body)
    {
        var claim = await SingleAsync("public static class C { [ZeroAllocations] public static object M(int x) { " + body + " } }");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    private static async Task<WorkerClaimResult> SingleAsync(string source, OptimizationLevel optimization = OptimizationLevel.Debug)
    {
        var compilation = TestCompilation.CreateExact(
            "Boxing",
            [("Subject.cs", "using System;\nusing SharpProof.Attributes;\n" + source + "\n")]
        );
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(optimization));
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        Assert.That(response.ClaimResults, Has.Length.EqualTo(1));
        return response.ClaimResults[0];
    }
}
