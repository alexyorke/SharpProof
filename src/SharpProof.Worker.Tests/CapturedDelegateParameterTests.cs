using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A member of a class or struct with a primary constructor reads a captured delegate parameter from the type's own storage:
// an unconstrained reference, possibly null, that the member may invoke as an unknown call. A claim that depends on the
// delegate, on its result, or on two reads agreeing is never Proven; a claim true for every delegate is. Each case also
// proves a tautology about the same member, so a member that stops lowering cannot pass the refusals by being Unknown.
[TestFixture]
public sealed class CapturedDelegateParameterTests
{
    private const string Box = "public sealed class Box(System.Func<int> source, System.Action action, int limit) { public int Count; ";

    [TestCase("public bool Has() { return source != null; }", "bool", "Contract.Result<bool>() || !Contract.Result<bool>()", "Proven")]
    [TestCase("public bool Has() { return source != null; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Has() { return source != null; }", "bool", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Same() { return source == source; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public int Call() { return source(); }", "int", "Contract.Result<int>() == 5", "NotProven")]
    [TestCase("public int Twice() { return source() + source(); }", "int", "Contract.Result<int>() % 2 == 0", "NotProven")]
    [TestCase("public int Run() { Count = 1; action(); return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("public int Run() { Count = 1; action?.Invoke(); return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("public int Run() { return limit > 0 ? 1 : 1; }", "int", "Contract.Result<int>() == 1", "Proven")]
    public async Task AMemberReadsACapturedDelegateParameterAsAnUnknownReference(string member, string returns, string claim, string expected)
    {
        ArgumentNullException.ThrowIfNull(returns);
        var control = await VerifyAsync(WithClaim(member, "Contract.Ensures(Contract.Result<" + returns + ">() == Contract.Result<" + returns + ">());"));
        Assert.That(control.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), "the member must lower");
        var result = await VerifyAsync(WithClaim(member, "Contract.Ensures(" + claim + ");"));
        if (expected == "Proven")
        { Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString()); }
        else
        { Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString()); }
    }

    private static string WithClaim(string member, string ensures)
    {
        ArgumentNullException.ThrowIfNull(member);
        var brace = member.IndexOf('{', StringComparison.Ordinal);
        return Box + member[..(brace + 1)] + " " + ensures + member[(brace + 1)..] + " }";
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = new ShadowTestProject("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
