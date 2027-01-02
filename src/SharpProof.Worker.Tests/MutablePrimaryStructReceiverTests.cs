using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MutablePrimaryStructReceiverTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public struct PS(int x) { public int Get() => x; }\n"
        + "public struct PSW(int x) { public int Inc() { x++; return x; } }\n"
        + "public struct PSWF(int x) { public int Y; public int Bump() { Y++; return Y; } }\n";

    [TestCase("[DoesNotThrow] public static int M(PS s) => s.Get();", "Proven")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 4); var s = new PSWF(0) { Y = 3 }; s.Bump(); return s.Y; }",
        "Proven"
    )]
    // The counterexample (Result == 4) is found but not replayable through the
    // primary-construction havoc, so the outcome is Unknown rather than Refuted;
    // either way the false claim is not Proven.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var s = new PSWF(0) { Y = 3 }; s.Bump(); return s.Y; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static int M(PSW s) => s.Inc();", "Unknown")]
    [TestCase(
        "public static int M(PS s) { Contract.Ensures(Contract.Result<int>() == 0); return s.Get(); }",
        "Unknown"
    )]
    public async Task ClaimsOverAMutablePrimaryStructReceiver(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
