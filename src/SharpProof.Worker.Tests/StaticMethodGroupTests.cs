using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A static method group converted to a delegate runs nothing: its value is an unknown reference, which the compiler may
// have cached, and the method's body runs only when the delegate is invoked, by this body or by a callee that receives
// it. A claim that depends on what the delegate does, on whether two conversions give one object, or on the state the
// target changes is never Proven. Each case also proves a tautology about the same body, so a body that stops lowering
// cannot pass the refusals by being Unknown.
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

    // The conversion itself changes nothing the body can observe.
    [TestCase("int", "int x", "System.Func<int, int> f = Twice; return x + 1;", "Contract.Result<int>() == x + 1", "Proven")]
    [TestCase("int", "int x", "Hook(Bump); return x + 1;", "Contract.Result<int>() == x + 1", "Proven")]
    // The target runs when a callee invokes the delegate, so a fact about its effect is not proved, even where the callee
    // shown here never invokes it: the delegate may be kept and invoked later.
    [TestCase("int", "", "var before = Count; Hook(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 0", "NotProven")]
    [TestCase("int", "", "var before = Count; Run(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("int", "", "var before = Count; Run(Bump); return Count == before ? 1 : 0;", "Contract.Result<int>() == 0", "NotProven")]
    // The same through a delegate held in a local, which this body invokes itself.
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
    // The target's result is unknown to the body.
    [TestCase("int", "int x", "return Apply(Twice, x);", "Contract.Result<int>() == x + x", "NotProven")]
    [TestCase("int", "int x", "return Apply(Twice, x);", "Contract.Result<int>() == x + 1", "NotProven")]
    // Two conversions of one method group may or may not be one object.
    [TestCase("bool", "", "return Same(Twice, Twice);", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("bool", "", "return Same(Twice, Twice);", "Contract.Result<bool>()", "NotRefuted")]
    // The conversion never gives null, which the model does not know.
    [TestCase("bool", "", "return Same(Twice, null);", "Contract.Result<bool>()", "NotProven")]
    // A callee that returns the delegate under a branch, and claims that branch refutes.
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
