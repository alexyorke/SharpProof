using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A member of a class or struct with a primary constructor reads a captured delegate parameter from the type's own storage:
// an unconstrained reference, possibly null, that the member may invoke as an unknown call. A claim that depends on the
// delegate, on its result, or on two reads agreeing is never Proven; a claim true for every delegate is. Each case also
// proves what an added early return of the default gives, which holds only if the body lowers: a tautology such as
// `Result == Result` is Proven even when it does not.
[TestFixture]
public sealed class CapturedDelegateParameterTests
{
    private const string Box = "public sealed class Box(System.Func<int> source, System.Action action, int limit) { public int Count; ";

    [TestCase("public bool Has() { return source != null; }", "bool", "Contract.Result<bool>() || !Contract.Result<bool>()", "Proven")]
    [TestCase("public bool Has() { return source != null; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Has() { return source != null; }", "bool", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Same() { return (object)source == (object)source; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public int Call() { return source(); }", "int", "Contract.Result<int>() == 5", "NotProven")]
    [TestCase("public int Twice() { return source() + source(); }", "int", "Contract.Result<int>() % 2 == 0", "NotProven")]
    [TestCase("public int Run() { Count = 1; action(); return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("public int Run() { Count = 1; action?.Invoke(); return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("public int Run() { return limit > 0 ? 1 : 1; }", "int", "Contract.Result<int>() == 1", "Proven")]
    public async Task AMemberReadsACapturedDelegateParameterAsAnUnknownReference(
        string member,
        string returns,
        string claim,
        string expected
    )
    {
        ArgumentNullException.ThrowIfNull(returns);

        var control = await VerifyAsync(Probed(member, "!probe || Contract.Result<" + returns + ">() == default(" + returns + ")"));

        Assert.That(control.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), "the member must lower: " + control.Reason);

        var result = await VerifyAsync(Probed(member, "probe || (" + claim + ")"));
        if (expected == "Proven")
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        }
        else
        {
            Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        }
    }

    // Creating a delegate from a method group and comparing delegates with `==` do not lower, so their controls are not Proven.
    [TestCase("public int Run() { return ((System.Func<int>)limit.GetHashCode)(); }", "int")]
    [TestCase("public bool Run() { return source == source; }", "bool")]
    public async Task AMemberThatDoesNotLowerFailsItsControl(string member, string returns)
    {
        ArgumentNullException.ThrowIfNull(returns);

        var control = await VerifyAsync(Probed(member, "!probe || Contract.Result<" + returns + ">() == default(" + returns + ")"));

        Assert.That(control.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), control.Reason.ToString());
    }

    // The member gets a `probe` parameter, the claim, and a path that returns the default when `probe` is set.
    private static string Probed(string member, string claim)
    {
        ArgumentNullException.ThrowIfNull(member);
        var open = member.IndexOf('(', StringComparison.Ordinal) + 1;
        var parameters = member.Insert(open, member[open] == ')' ? "bool probe" : "bool probe, ");
        var brace = parameters.IndexOf('{', StringComparison.Ordinal) + 1;
        return Box + parameters.Insert(brace, " Contract.Ensures(" + claim + "); if (probe) { return default; }") + " }";
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
