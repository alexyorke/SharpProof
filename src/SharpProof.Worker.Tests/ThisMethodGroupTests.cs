using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `M` or `this.M` used as a delegate makes a new delegate over `this`. Running
// it is an unknown call, which may change anything the method can reach.
[TestFixture]
public sealed class ThisMethodGroupTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public static class Host { public static void Run(Action action) { } public static void Keep(Action action) { } }\n";

    private const string Members =
        "public int Count; public void Bump() { Count++; } " + "public Action Pick(bool b) { if (b) { return null; } return Bump; } ";

    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Action a = Bump; a(); return Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Host.Keep(this.Bump); Count = 0; Console.WriteLine(); return Count; }",
        "Unknown"
    )]
    [TestCase("public int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Action a = Bump; return Count; }", "Proven")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); Action x = Bump, y = Bump; return x == y; }", "Unknown")]
    // A source callee returns the delegate under a branch.
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); return Pick(false) == null; }", "Refuted")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); return Pick(true) == null; }", "Proven")]
    [TestCase("[DoesNotThrow] public Action M() { return Bump; }", "Proven")]
    [TestCase("[EnforcePure] public Action M() { return Bump; }", "Proven")]
    [TestCase("[ZeroAllocations] public Action M() { return Bump; }", "Refuted")]
    public async Task ClaimsOverADelegateOfThis(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + Members + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
