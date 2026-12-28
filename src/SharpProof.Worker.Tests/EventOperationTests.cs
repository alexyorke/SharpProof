using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A read of a field-like event is an unconstrained, possibly null delegate, and `+=` or `-=` is an unknown call to the
// event's accessor. A claim that depends on the delegate, or on state an accessor or a subscriber could change, is never
// Proven. A tautology is proved even for a body that does not lower, so each case first adds a path that returns the
// default and proves that it does: that needs the whole member to lower, so a member that stops lowering cannot pass the
// refusals by being Unknown.
[TestFixture]
public sealed class EventOperationTests
{
    private const string Box =
        "public sealed class Box { public int Count; public event System.Action E; "
        + "public static event System.Action S; public System.Action Pick(bool flag) { if (flag) return E; return null; } ";

    [TestCase("public bool Has() { return E != null; }", "bool", "Contract.Result<bool>() || !Contract.Result<bool>()", "Proven")]
    [TestCase("public bool Has() { return E != null; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Has() { return E != null; }", "bool", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Has() { return S != null; }", "bool", "!Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Picked() { return Pick(true) == null; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public bool Picked() { return Pick(true) != null; }", "bool", "Contract.Result<bool>()", "NotProven")]
    [TestCase("public int Raise() { Count = 1; E?.Invoke(); return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase(
        "public int Raise() { Count = 1; var h = S; if (h != null) h(); return Count; }",
        "int",
        "Contract.Result<int>() == 1",
        "NotProven"
    )]
    [TestCase("public int Add(System.Action h) { Count = 1; E += h; return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase("public int Remove(System.Action h) { Count = 1; E -= h; return Count; }", "int", "Contract.Result<int>() == 1", "NotProven")]
    [TestCase(
        "public int Add(System.EventHandler h) { Count = 1; System.AppDomain.CurrentDomain.ProcessExit += h; return Count; }",
        "int",
        "Contract.Result<int>() == 1",
        "NotProven"
    )]
    public async Task AnEventIsReadAsAnUnknownDelegateAndSubscribedByAnUnknownCall(
        string member,
        string returns,
        string claim,
        string expected
    )
    {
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

    // The null receiver of an instance event faults, and so may the invocation of the delegate read from it.
    [TestCase("public int Run(Box other, System.Action h) { other.E += h; return 1; }")]
    [TestCase("public int Run(Box other) { var h = other.E; return 1; }")]
    [TestCase("public int Run() { E(); return 1; }")]
    [TestCase("public int Run(System.Action h) { E += h; return 1; }")]
    public async Task AnEventUseThatMayThrowIsNotProvenNotToThrow(string member)
    {
        var source = Probed(member, "!probe || Contract.Result<int>() == 0")
            .Replace("public int Run", "[DoesNotThrow] public int Run", StringComparison.Ordinal);
        var control = await VerifyAsync(source);

        Assert.That(control.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), "the member must lower: " + control.Reason);

        var result = await VerifyAsync(source, WorkerClaimKind.Effect);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A read whose receiver does not lower (a struct method group), and a read of a struct's event, keep their refusal.
    [TestCase(
        "public struct Holder { public Box Self() { return new Box(); } } public class Box { public event System.Action E; ",
        "public bool Has() { Holder h = default; return ((System.Func<Box>)h.Self)().E != null; }"
    )]
    [TestCase("public struct Box { public event System.Action E; ", "public bool Has() { return E != null; }")]
    public async Task AnEventReadThatDoesNotLowerStaysUnknown(string type, string member)
    {
        var result = await VerifyAsync(Probed(member, "!probe || !Contract.Result<bool>()", type));

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The member gets a `probe` parameter, the claim, and a path that returns the default when `probe` is set.
    private static string Probed(string member, string claim, string type = Box)
    {
        ArgumentNullException.ThrowIfNull(member);
        var open = member.IndexOf('(', StringComparison.Ordinal) + 1;
        var parameters = member.Insert(open, member[open] == ')' ? "bool probe" : "bool probe, ");
        var brace = parameters.IndexOf('{', StringComparison.Ordinal) + 1;
        return type + parameters.Insert(brace, " Contract.Ensures(" + claim + "); if (probe) { return default; }") + " }";
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source, WorkerClaimKind kind = WorkerClaimKind.Postcondition)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(claim => claim.Kind == kind);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
