using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class LocalFunctionFramePlacementTests
{
    [TestCase("int Read() => n; return Read();", true)]
    [TestCase(
        "void Read() { System.GC.KeepAlive(n); } if (n != n) { System.Action callback = Read; System.GC.KeepAlive(callback); } return n;",
        false
    )]
    [TestCase(
        "int Read() => n; if (n != n) { var query = from x in new[] { 1 } select x + n; System.GC.KeepAlive(query); } return Read();",
        false
    )]
    public async Task DirectCallsAndMethodGroupsHaveDifferentAllocationRequirements(string body, bool proven)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var source =
            "using System.Linq; using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int M(int n) { "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }
}
