using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `m.P += x` and `m.P++` call the getter, evaluate x, apply the operator and call the setter with the result. The receiver
// is evaluated once, before the getter runs.
[TestFixture]
public sealed class PropertyMutationTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public class Meter {\n"
        + "  int v; int ups;\n"
        + "  public int Level { get { return v; } set { v = value; ups++; } }\n"
        + "  public int Ups { get { return ups; } }\n"
        + "  public virtual int Open { get; set; }\n"
        + "}\n"
        + "public struct Sv { int v; public int Level { get { return v; } set { v = value; } } }\n";

    // The setter stores what the operator computed from what the getter gave.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += 4; return m.Level == 7; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level -= 4; return m.Level == -1; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level *= 4; return m.Level == 12; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level++; return m.Level == 4; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); --m.Level; return m.Level == 2; }"
    )]
    // The value is the one read for a postfix operator, and the one stored for the others.
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 3); return m.Level++; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 4); return ++m.Level; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 5); return m.Level += 2; }"
    )]
    // The setter ran once.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m.Level += 1; return m.Ups == 1; }"
    )]
    // The operator reads the value the getter gave before the right-hand side ran.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += (m.Level = 10); return m.Level == 13; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += m.Level; return m.Level == 6; }"
    )]
    // The receiver is the object the variable named when the statement began.
    [TestCase(
        "public bool M(Meter a, Meter c) { Contract.Requires(a != null && c != null && a != c && a.Level == 1 && c.Level == 100); Contract.Ensures(Contract.Result<bool>()); var p = a; p.Level += (p = c).Level; return a.Level == 101 && c.Level == 100; }"
    )]
    // A receiver that is a call runs once, before the getter.
    [TestCase(
        "static Meter Same(Meter m) { return m; } public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); Same(m).Level += 4; return m.Level == 7; }"
    )]
    // A property of this.
    [TestCase(
        "int w; public int Lv { get { return w; } set { w = value; } } public bool M() { Contract.Ensures(Contract.Result<bool>()); Lv = 1; Lv += 2; Lv++; return Lv == 4; }"
    )]
    // A receiver that may be null is not a fault when the contract excludes it.
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.Level++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m, int x) { Contract.Requires(m != null); m.Level += x; }")]
    public async Task AMutatedPropertyStoresWhatTheOperatorComputed(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // An unknown accessor gives and takes unknown values.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null); Contract.Ensures(Contract.Result<bool>()); var o = m.Open; m.Open += 1; return m.Open == o + 1; }"
    )]
    // The value read back is the one stored, not another.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += 4; return m.Level == 8; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 4); return m.Level++; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 3); return ++m.Level; }"
    )]
    // The getter ran before the right-hand side, not after.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += (m.Level = 10); return m.Level == 20; }"
    )]
    // The setter ran once.
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m.Level += 1; return m.Ups == 2; }"
    )]
    // The store does not go to the object the variable names after the right-hand side reassigned it.
    [TestCase(
        "public bool M(Meter a, Meter c) { Contract.Requires(a != null && c != null && a != c && a.Level == 1 && c.Level == 100); Contract.Ensures(Contract.Result<bool>()); var p = a; p.Level += (p = c).Level; return c.Level == 101; }"
    )]
    // A receiver that may be null can throw.
    [TestCase("[DoesNotThrow] public void M(Meter m) { m.Level++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { m.Open += 1; }")]
    // A checked result can leave the range, and an unknown accessor can throw.
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); checked { m.Level++; } }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.Open++; }")]
    // A store to a copy of a struct is not the store to the variable.
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level += 1; return s.Level == 1; }")]
    public async Task AMutatedPropertyIsNotMoreThanItIs(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A property of a struct's this is a place, so a held value would store to a copy.
    [TestCase(
        "int w; public int Lv { get { return w; } set { w = value; } } public bool M() { Contract.Ensures(Contract.Result<bool>()); Lv = 1; Lv += 2; return Lv == 3; }"
    )]
    public async Task AMutatedPropertyOfAStructThisIsNotMoreThanItIs(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, "public struct C { ");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string container = "public sealed class C { ")
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + container + member + " }\n");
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
