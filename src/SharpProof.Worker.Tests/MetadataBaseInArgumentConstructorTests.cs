using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A declared constructor of a class whose base class is not a source class runs as an unknown call, and it takes
// `in` arguments. The call may throw and may write anything the program can reach, so nothing about its object is
// proven, and a value it could change through an alias is not kept across it.
[TestFixture]
public sealed class MetadataBaseInArgumentConstructorTests
{
    private const string Types = "using SharpProof.Attributes;\n";
    private const string Probe =
        "public struct T { public int X; }\n"
        + "public static class Globals { public static T G; public static int I; }\n"
        + "public sealed class Writer : System.Exception { public Writer(in T t) : base(\"m\") { Globals.G.X = 5; } }\n"
        + "public sealed class IntWriter : System.Exception { public IntWriter(in int v) : base(\"m\") { Globals.I = 5; } }\n"
        + "public sealed class Quiet : System.Exception { public Quiet(in int v) : base(\"m\") { } }\n"
        + "public sealed class QuietStruct : System.Exception { public QuietStruct(in T t) : base(\"m\") { } }\n"
        + "public sealed class Reader : System.Exception { public readonly int V; public Reader(in int v) : base(\"m\") { V = v; } }\n"
        + "public sealed class Thrower : System.Exception { public Thrower(in int v) : base(\"m\") { if (v < 0) throw new System.ArgumentException(\"v\"); } }\n";

    // The caller's locals are not reachable by the constructor, and the other arguments are values.
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var r = new Reader(x); return x + 1; }"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); var r = new Reader(x + 1); return 7; }")]
    [TestCase(
        "public static int M(int x, int y) { Contract.Requires(x > -1000 && x < 1000 && y > -1000 && y < 1000); Contract.Ensures(Contract.Result<int>() == x + y); var r = new Reader(in x); return x + y; }"
    )]
    public async Task AValueTheConstructorCannotReachIsKept(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The constructor can store into a static that the method's `in` parameter names, so what the parameter held
    // before the call is not what it holds after it.
    [TestCase(
        "public static int M(in int n) { Contract.Ensures(Contract.Result<int>() == 0); var before = n; var w = new IntWriter(n); return n - before; }"
    )]
    [TestCase(
        "public static int M(in T nt) { Contract.Ensures(Contract.Result<int>() == 0); var before = nt.X; var w = new Writer(nt); return nt.X - before; }"
    )]
    // A constructor that writes nothing is no different: the parameter is the caller's own storage, which any
    // unknown call may change, so the verifier does not keep it across the call.
    [TestCase(
        "public static int M(in int n) { Contract.Ensures(Contract.Result<int>() == 0); var before = n; var w = new Quiet(n); return n - before; }"
    )]
    [TestCase(
        "public static int M(in T nt) { Contract.Ensures(Contract.Result<int>() == 0); var before = nt.X; var w = new QuietStruct(nt); return nt.X - before; }"
    )]
    public async Task AnInParameterIsNotKeptAcrossAnUnknownConstructor(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The constructor can throw, can return a different object than the claim wants, and allocates.
    [TestCase("[DoesNotThrow] public static int M(int x) { var r = new Thrower(x); return x; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var r = new Reader(x); return r.V; }")]
    public async Task TheUnknownConstructorProvesNothingAboutItsObject(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AZeroAllocationClaimOnTheCreationIsRefuted()
    {
        var result = await ResultAsync("[ZeroAllocations] public static int M(int x) { var r = new Reader(x); return x; }");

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
