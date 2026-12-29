using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ExpressionTreeConversionTests
{
    private const string Types =
        "using System;\nusing System.Linq.Expressions;\nusing SharpProof.Attributes;\n"
        + "public static class Trees { public static int Count; public static void Keep(object tree) { } "
        + "public static int Take(Expression<Func<int, bool>> tree) { Console.WriteLine(tree); return 0; } "
        + "public static Expression<Func<int, bool>> Pick(bool b) { if (b) { return null; } return x => x > 0; } "
        + "public static Expression<Func<int, bool>> Over(bool b, int least) { if (b) { return null; } return x => x > least; } }\n";

    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Trees.Pick(true) != null; }", "Refuted")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); return Trees.Pick(true) != null; }", "Proven")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); return Trees.Pick(false) != null; }", "Unknown")]
    [TestCase("public static bool M(bool b) { Contract.Ensures(Contract.Result<bool>()); return Trees.Pick(b) == null; }", "Unknown")]
    [TestCase("public static bool M(int n) { Contract.Ensures(Contract.Result<bool>()); return Trees.Over(true, n) != null; }", "Refuted")]
    [TestCase("public static bool M(int n) { Contract.Ensures(!Contract.Result<bool>()); return Trees.Over(true, n) != null; }", "Proven")]
    [TestCase(
        "public static bool M(int n) { Contract.Ensures(!Contract.Result<bool>()); return Trees.Over(false, n) != null; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Trees.Count; var tree = Trees.Pick(false); return Trees.Count - before; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static object M() { return Trees.Pick(false); }", "Unknown")]
    [TestCase("[EnforcePure] public static object M() { return Trees.Pick(false); }", "Unknown")]
    [TestCase("[ZeroAllocations] public static object M() { return Trees.Pick(false); }", "Unknown")]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<int>() == 1); Expression<Func<int, bool>> e = y => y > x; Trees.Keep(e); return x; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<int>() == 1); var before = x; Expression<Func<int, bool>> e = y => y > x; return before; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(string s) { Contract.Requires(s == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); Expression<Func<int, bool>> e = y => y > s.Length; Trees.Keep(e); return s; }",
        "Unknown"
    )]
    [TestCase(
        "public static string M(string s) { Contract.Requires(s == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); Trees.Take(y => y > s.Length); return s; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Requires(s == \"aaaa\"); Contract.Ensures(Contract.Result<bool>()); bool before = s == \"aaaa\"; Expression<Func<int, bool>> e = y => y > s.Length; return before; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); Trees.Take(y => y > s.Length); return 1; }",
        "Proven"
    )]
    public async Task ClaimsOverAnExpressionTree(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
