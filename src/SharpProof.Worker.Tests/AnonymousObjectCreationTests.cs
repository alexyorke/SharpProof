using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `new { A = a, B = b }` evaluates its values in the order written, then creates an object of a class the model does not
// know. The values stay as they were, and what the object holds is an unknown value of its type.
[TestFixture]
public sealed class AnonymousObjectCreationTests
{
    private const string Types = "using SharpProof.Attributes;\n" + "public sealed class Box { public int Value; }\n";

    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); int y = x; var o = new { A = y++, B = y }; return y; }"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x * 2); var o = new { A = x }; return x + x; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == (x > 0 ? 1 : 0)); if (x > 0) { var o = new { A = x }; return 1; } return 0; }"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 3); var o = new { b, N = 1 }; return 3; }"
    )]
    public async Task AClaimAboutTheLocalValuesStillHolds(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The values run in the order written, so an increment in the first reaches the second and the caller.
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int y = x; var o = new { A = y++ }; return y; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); int y = x; var o = new { A = y++, B = y }; return y - x; }"
    )]
    public async Task AClaimThatTheOrderOfTheValuesBreaksIsRefuted(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // What the object holds is read through the compiler's getter, which the model does not know.
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var o = new { A = x }; return o.A; }")]
    public async Task AClaimAboutWhatTheObjectHoldsIsNotDecided(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
