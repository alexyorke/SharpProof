using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StaticMethodGroupTests
{
    private const string Members =
        "public static int Count; public static int Twice(int x) { return x + x; } "
        + "public static void Bump() { Count++; } public static void Run(System.Action callback) { callback(); } "
        + "public static int Apply(System.Func<int, int> f, int v) { return f(v); } "
        + "public static void Hook(System.Action callback) { } "
        + "public static System.Func<int, int> Pick(bool b) { return b ? Twice : null; } "
        + "public static bool Same(System.Func<int, int> a, System.Func<int, int> b) { return (object)a == b; } ";

    [TestCase("int", "int x", "System.Func<int, int> f = Twice; return x + 1;", "Contract.Result<int>() == x + 1", "Proven")]
    [TestCase("int", "int x", "Hook(Bump); return x + 1;", "Contract.Result<int>() == x + 1", "Proven")]
    [TestCase("int", "", "var before = Count; Hook(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 0", "NotProven")]
    [TestCase("int", "", "var before = Count; Run(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("int", "", "var before = Count; Run(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 0", "NotProven")]
    [TestCase(
        "int",
        "",
        "var before = Count; System.Action a = Bump; a(); return Count == before ? 1 : 0;",
        "Contract.Result<int>() == 1",
        "NotProven"
    )]
    [TestCase(
        "int",
        "",
        "var before = Count; System.Action a = Bump; a(); return Count == before ? 1 : 0;",
        "Contract.Result<int>() == 0",
        "NotProven"
    )]
    [TestCase("int", "int x", "System.Func<int, int> f = Twice; return f(x);", "Contract.Result<int>() == x + x", "NotProven")]
    [TestCase("int", "int x", "return Apply(Twice, x);", "Contract.Result<int>() == x + x", "NotProven")]
    [TestCase("int", "int x", "return Apply(Twice, x);", "Contract.Result<int>() == x + 1", "NotProven")]
    [TestCase("bool", "", "return Same(Twice, Twice);", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("bool", "", "return Same(Twice, Twice);", "Contract.Result<bool>()", "NotRefuted")]
    [TestCase("bool", "", "return Same(Twice, null);", "Contract.Result<bool>()", "NotProven")]
    [TestCase("int", "bool b", "var f = Pick(b); return f == null ? 0 : 1;", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("int", "bool b", "var f = Pick(b); return f == null ? 0 : 1;", "Contract.Result<int>() == 0", "NotProven")]
    [TestCase("int", "bool b", "var f = Pick(b); return f == null ? 0 : 1;", "Contract.Result<int>() == (b ? 1 : 0)", "NotRefuted")]
    public async Task AStaticMethodGroupIsAnUnknownReferenceThatRunsNothing(
        string returns,
        string parameters,
        string body,
        string claim,
        string expected
    )
    {
        var method = "public static " + returns + " T(" + parameters + ") { Contract.Ensures(" + claim + "); " + body + " }";
        var control =
            "public static "
            + returns
            + " T("
            + parameters
            + ") { Contract.Ensures(Contract.Result<"
            + returns
            + ">() == Contract.Result<"
            + returns
            + ">()); "
            + body
            + " }";

        Assert.That(
            (await VerifyAsync("public static class C { " + Members + control + " }")).Outcome,
            Is.EqualTo(WorkerClaimOutcome.Proven),
            "the body must lower"
        );

        var result = await VerifyAsync("public static class C { " + Members + method + " }");
        switch (expected)
        {
            case "NotProven":
                Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
                break;
            case "NotRefuted":
                Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
                break;
            default:
                Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), result.Reason.ToString());
                break;
        }
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.Postcondition && claim.ToString()!.Contains('T', StringComparison.Ordinal)
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
