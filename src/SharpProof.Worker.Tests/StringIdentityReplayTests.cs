using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The object identity of a string concatenated at run time is not modeled. A
// candidate violation whose replay needs it stays unknown: it neither refutes
// the claim nor fails the run, and nothing is proved without it.
[TestFixture]
public sealed class StringIdentityReplayTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public sealed class Box { public string F; public string P { get => F; set => throw new System.InvalidOperationException(); } }\n"
        + "public static class Names { "
        + "public static string[] Null() { string s = null; var t = s + \"x\"; return new string[1]; } "
        + "public static string[] Argument(string s) { var t = s + \"x\"; return new string[1]; } "
        + "public static string[] Field(Box b) { var t = b.F + b.F; return new string[1]; } "
        + "public static string[] Store(Box b) { b.F = b.F + \"x\"; return new string[1]; } "
        + "public static string[] Pick(bool n, Box b) { if (n) { return null; } b.F = b.F + \"x\"; return new string[1]; } public static string Text() { string s = null; return s + \"x\"; } }\n";

    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Names.Null() != null; }", "Unknown")]
    [TestCase("public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return Names.Argument(s) != null; }", "Unknown")]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Field(b) != null; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Store(b) != null; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); return Names.Store(b).Length; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Pick(false, b) != null; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static void M(Box b) { Contract.Requires(b != null); var v = b.P + \"x\"; b.P = v; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static void M(Box b) { Contract.Requires(b != null); b.P += \"x\"; }", "Unknown")]
    // A false claim over such a callee is never proved.
    [TestCase(
        "public static bool M() { object first = Names.Text(); object second = Names.Text(); Contract.Ensures(Contract.Result<bool>()); return first == second; }",
        "Unknown"
    )]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); return Names.Null() != null; }", "Unknown")]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(!Contract.Result<bool>()); return Names.Field(b) != null; }",
        "Unknown"
    )]
    [TestCase("public static void M(string s) { Contract.Ensures(false); var made = Names.Argument(s); }", "Unknown")]
    // A violation that does not depend on such an identity is still refuted.
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Pick(true, b) != null; }",
        "Refuted"
    )]
    [TestCase("public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); var t = s + \"x\"; return 2; }", "Refuted")]
    public async Task ReplayOfAComputedStringIdentityStaysUnknown(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), response.FailureReason.ToString());

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
