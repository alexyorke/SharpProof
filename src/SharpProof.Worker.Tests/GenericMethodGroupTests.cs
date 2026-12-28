using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A delegate over a generic static method runs nothing when it is made.
// Running it is an unknown call.
[TestFixture]
public sealed class GenericMethodGroupTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    private const string Members =
        "public static int Count; static void Bump<T>() { Count++; } "
        + "static void Tick() { Count++; } static Action Pick(bool b) { if (b) { return null; } return Bump<int>; } ";

    // A static method group is an opaque boundary, generic or not (see Tick):
    // nothing past it is refuted, and the static it may run past is not kept.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Action a = Bump<int>; a(); return Count; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Action a = Bump<int>; return Count; }",
        "Unknown"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Pick(false) == null; }", "Unknown")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Pick(true) == null; }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M() { return Bump<string>; }", "Proven")]
    [TestCase("[EnforcePure] public static Action M() { return Bump<string>; }", "Proven")]
    [TestCase("[ZeroAllocations] public static Action M() { return Bump<string>; }", "Unknown")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; Action a = Tick; return Count; }",
        "Unknown"
    )]
    public async Task ClaimsOverADelegateOfAGenericMethod(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + Members + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
