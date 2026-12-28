using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnknownConstructorInStructTests
{
    private const string Types = "using SharpProof.Attributes;\n";
    private const string Probe =
        "public struct T { public int X; }\n"
        + "public struct U { public double D; public int I; }\n"
        + "public static class Globals { public static T G; }\n"
        + "public sealed class Quiet : System.Exception { public Quiet(in T t) : base(\"m\") { } }\n"
        + "public sealed class QuietU : System.Exception { public QuietU(in U u, string m = null) : base(m) { } }\n"
        + "public sealed class Writer : System.Exception { public Writer(in T t) : base(\"m\") { Globals.G.X = 5; } }\n"
        + "public sealed class Thrower : System.Exception { public Thrower(in T t) : base(\"m\") { if (t.X < 0) throw new System.ArgumentException(\"t\"); } }\n";

    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); T t = default; t.X = 3; var r = new Quiet(t); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 2); U u = default; var r = new QuietU(u); return x + 2; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); T t = default; var r = new Quiet(in t); return 7; }"
    )]
    public async Task AValueTheStructCannotReachIsKept(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); T t = default; t.X = 3; var r = new Quiet(t); return t.X; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.G.X; var r = new Writer(Globals.G); return Globals.G.X - before; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); T t = default; var before = Globals.G.X; var r = new Writer(t); return Globals.G.X - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { T t = default; var r = new Thrower(t); return x; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); T t = default; var r = new Quiet(t); return r.Message.Length; }"
    )]
    public async Task TheUnknownConstructorProvesNothingAboutItsEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AZeroAllocationClaimOnTheCreationIsRefuted()
    {
        var result = await ResultAsync("[ZeroAllocations] public static int M(int x) { T t = default; var r = new Quiet(t); return x; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + Probe + "public sealed class C { " + member + " }\n");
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
