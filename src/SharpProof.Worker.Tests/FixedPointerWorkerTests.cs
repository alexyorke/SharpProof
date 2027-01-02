using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class FixedPointerWorkerTests
{
    [Test]
    public async Task FixedReadKeepsTheReturnContract()
    {
        var result = await ResultAsync("""
            public static unsafe int Target(int[] values)
            {
                Contract.Ensures(Contract.Result<int>() == 1);
                fixed (int* p = values) { _ = *p; }
                return 1;
            }
            """);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task PinnedWriteVisibilityIsNotClaimed()
    {
        var result = await ResultAsync("""
            public static unsafe int Target(int[] values)
            {
                Contract.Ensures(Contract.Result<int>() == 5);
                fixed (int* p = values) { *p = 5; }
                return values[0];
            }
            """);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task PinnedReadValueIsNotClaimed()
    {
        var result = await ResultAsync("""
            public static unsafe int Target(int[] values)
            {
                Contract.Ensures(Contract.Result<int>() == values[0]);
                fixed (int* p = values) { return *p; }
            }
            """);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var source = "using SharpProof.Attributes;\npublic static class Subject { " + member + " }";
        var compilation = TestCompilation.Create(
            "FixedPointerWorker",
            [("Subject.cs", source)],
            allowUnsafe: true);
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken));
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Subject.Target", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
