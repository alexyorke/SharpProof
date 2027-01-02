using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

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

    [TestCase("snapshot", true)]
    [TestCase("Count", false)]
    public async Task EventTupleSnapshotSurvivesCallbackInvocation(string returned, bool proven)
    {
        var result = await VerifyAsync(
            Box + "public int Raise(int n) { Contract.Ensures(Contract.Result<int>() == n); "
            + "System.Action callback; (callback, Count) = (E, n); int snapshot = Count; "
            + "callback?.Invoke(); return " + returned + "; } }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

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

    [TestCase("public struct Box { public event System.Action E; ", "public bool Has() { return E != null; }")]
    public async Task AGuardedStructEventReadCanBeProven(string type, string member)
    {
        var result = await VerifyAsync(Probed(member, "!probe || !Contract.Result<bool>()", type));

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public struct Box { public event System.Action E; [DoesNotThrow] public bool Has() => E != null; }", true)]
    [TestCase("public struct Box { public event System.Action E; [EnforcePure] public bool Has(Box other) => other.E != null; }", true)]
    [TestCase("public class Box { public event System.Action E; [DoesNotThrow] public bool Has(Box other) => other.E != null; }", false)]
    [TestCase("public sealed class Holder { public Box Value; } public struct Box { public event System.Action E; " +
        "[DoesNotThrow] public bool Has(Holder holder) => holder.Value.E != null; }", false)]
    [TestCase("public struct Box { public event System.Action E; [DoesNotThrow] public void Raise() { E?.Invoke(); } }", false)]
    [TestCase(
        "public class Box { public event System.Action E { add { throw new System.InvalidOperationException(); } remove { } } " +
        "[DoesNotThrow] public void Subscribe(System.Action h) { E += h; } }", false)]
    public async Task EventReadsPreserveReceiverAndAccessorEffects(string source, bool proven)
    {
        var result = await VerifyAsync(source, WorkerClaimKind.Effect);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("probe || Contract.Result<bool>()")]
    [TestCase("probe || !Contract.Result<bool>()")]
    public async Task StructEventReadsKeepBothDelegateStates(string claim)
    {
        var result = await VerifyAsync(Probed("public bool Has() { return E != null; }", claim,
            "public struct Box { public event System.Action E; "));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AnEventReadFromAStructMethodGroupLowers()
    {
        const string type = "public struct Holder { public Box Self() { return new Box(); } } public class Box { public event System.Action E; ";
        const string member = "public bool Has() { Holder h = default; return ((System.Func<Box>)h.Self)().E != null; }";
        var control = await VerifyAsync(Probed(member, "!probe || !Contract.Result<bool>()", type));

        Assert.That(control.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), control.Reason.ToString());
    }

    [Test]
    public async Task PlainAccessorSubscriptionLowersDespiteStaticConstructor()
    {
        const string type =
            "public sealed class Box { public static int Boots; static Box() { Boots++; } public event System.Action E { add { } remove { } } ";
        const string member = "public int Run(Box other, System.Action h) { other.E += h; return 1; }";
        var control = await VerifyAsync(Probed(member, "!probe || Contract.Result<int>() == 0", type));

        Assert.That(control.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), "the member must lower: " + control.Reason);

        var result = await VerifyAsync(Probed(member, "probe || Contract.Result<int>() == 1", type));

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task PlainAccessorSubscriptionDoesNotProveAccessorBodyEffectsAbsent()
    {
        const string type =
            "public sealed class Box { public static int Boots; static Box() { Boots++; } public event System.Action E { add { Boots++; } remove { } } ";
        var result = await VerifyAsync(Probed(
            "public int Run(Box other, System.Action h) { other.E += h; return Boots; }",
            "probe || Contract.Result<int>() == 1",
            type
        ));

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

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
