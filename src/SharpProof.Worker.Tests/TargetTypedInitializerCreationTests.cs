using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A target-typed `new(...) { Member = value }` of a class creates one object, runs the constructor, then runs the
// initializer's stores on it, and the result is that object.
[TestFixture]
public sealed class TargetTypedInitializerCreationTests
{
    private const string Types = "using SharpProof.Attributes;\n";
    private const string Fields = "public sealed class P { public int A; public int B; }\n";
    private const string Properties = "public sealed class P { public int A { get; set; } public int B { get; set; } }\n";
    private const string Constructed = "public sealed class P { public int A; public int B; public P(int a) { A = a; B = 100; } }\n";
    private const string Setter = "public sealed class P { int a; public int A { get => a; set => a = value + 1; } }\n";

    [TestCase(
        Fields,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); P q = new() { A = x, B = x + 1 }; return q.B; }"
    )]
    [TestCase(
        Properties,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); P q = new() { A = x, B = x + 1 }; return q.A; }"
    )]
    [TestCase(
        Constructed,
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + x + 1); P q = new(x) { B = x + 1 }; return q.A + q.B; }"
    )]
    // The initializer runs after the constructor and replaces what it stored.
    [TestCase(
        Constructed,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); P q = new(x) { B = 7 }; return q.B; }"
    )]
    // What the constructor stored stays when the initializer does not name it.
    [TestCase(Constructed, "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 100); P q = new(x) { }; return q.B; }")]
    // A setter that runs code runs it on the created object.
    [TestCase(
        Setter,
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); P q = new() { A = x }; return q.A; }"
    )]
    // The target-typed object is the one returned.
    [TestCase(
        Fields,
        "static P Make(int x) => new() { B = x }; public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return Make(x).B; }"
    )]
    public async Task ATargetTypedCreationWithAnInitializerHoldsTheStoredValues(string types, string member)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(types, member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        Fields,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); P q = new() { A = x, B = x + 1 }; return q.B; }"
    )]
    [TestCase(
        Properties,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); P q = new() { A = x, B = x + 1 }; return q.A; }"
    )]
    [TestCase(
        Constructed,
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); P q = new(x) { B = x + 1 }; return q.B; }"
    )]
    [TestCase(
        Setter,
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x); P q = new() { A = x }; return q.A; }"
    )]
    // A division in the initializer can fault.
    [TestCase(Fields, "[DoesNotThrow] public static int M(int x) { P q = new() { A = 10 / x }; return q.A; }")]
    [TestCase(Constructed, "[DoesNotThrow] public static int M(int x) { P q = new(x) { B = 10 / x }; return q.A; }")]
    // A checked sum can overflow.
    [TestCase(Fields, "[DoesNotThrow] public static int M(int x) { P q = new() { A = checked(x + 1) }; return q.A; }")]
    public async Task ATargetTypedCreationWithAnInitializerIsNotMoreThanItIs(string types, string member)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(types, member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The creation allocates, so a claim of no allocation fails.
    [Test]
    public async Task AZeroAllocationClaimOnATargetTypedCreationIsRefuted()
    {
        var result = await ResultAsync(Fields, "[ZeroAllocations] public static int M(int x) { P q = new() { A = x }; return q.A; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string types, string member)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + types + "public sealed class C { " + member + " }\n");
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
