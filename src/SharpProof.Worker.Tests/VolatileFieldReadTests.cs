using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A read of a volatile field synchronizes with other threads. Its value is unknown on every read, no earlier heap fact holds
// after it, and a claim that forbids synchronization is never proved over it. The receiver is checked for null first.
[TestFixture]
public sealed class VolatileFieldReadTests
{
    private const string Header = """
        using SharpProof.Attributes;
        """;

    private const string Types = """
        public sealed class Cell
        {
            public int Value;
            public volatile int Shared;
            public volatile bool Stop;
            public volatile object Item;
            public static volatile int Total;
            public bool Stopped => Stop;
        }
        """;

    // The receiver's null check is the only fault, and a read allocates nothing.
    [TestCase("[DoesNotThrow] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(Cell c) { return c.Shared; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static int M() { return Cell.Total; }", "Proven")]
    [TestCase("[ZeroAllocations] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared + Cell.Total; }", "Proven")]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); while (!c.Stop) { } }", "Proven")]
    [TestCase("[DoesNotThrow] public static bool M(Cell c) { Contract.Requires(c != null); return c.Stopped; }", "Proven")]
    // A read synchronizes, so purity is not proved.
    [TestCase("[EnforcePure] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }", "Unknown")]
    [TestCase("[EnforcePure] public static int M() { return Cell.Total; }", "Unknown")]
    [TestCase("[EnforcePure] public static bool M(Cell c) { Contract.Requires(c != null); return c.Stopped; }", "Unknown")]
    [TestCase(
        "[AllowedCapabilities(SharpProofCapability.None)] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }",
        "Unknown"
    )]
    // The path that does not read is judged without the read.
    [TestCase(
        "[EnforcePure] public static int M(Cell c, int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return c.Shared; }",
        "Proven"
    )]
    // Two reads are not related, and a read is not related to what was stored.
    [TestCase(
        "public static bool M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<bool>()); return c.Shared == c.Shared; }",
        "Unknown"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Cell.Total == Cell.Total; }", "Unknown")]
    [TestCase(
        "public static bool M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<bool>()); return c.Item == c.Item; }",
        "Unknown"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var c = new Cell(); return c.Shared; }", "Unknown")]
    [TestCase(
        "public static object M() { Contract.Ensures(Contract.Result<object>() == null); var c = new Cell(); return c.Item; }",
        "Unknown"
    )]
    [TestCase(
        "public static object M() { Contract.Ensures(Contract.Result<object>() != null); var c = new Cell(); return c.Item; }",
        "Unknown"
    )]
    // A field stored before the read may be seen as another thread left it.
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); c.Value = 1; return c.Value; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); c.Value = 1; var s = c.Shared; return c.Value; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); c.Value = 1; var s = Cell.Total; return c.Value; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); c.Value = 1; var s = c.Stopped; return c.Value; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); var a = new int[1]; a[0] = 1; var s = c.Shared; return a[0]; }",
        "Unknown"
    )]
    // A precondition cannot speak of a later read.
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null && c.Shared > 0); Contract.Ensures(Contract.Result<int>() > 0); return c.Shared; }",
        "Unknown"
    )]
    // A store stays unsupported.
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); c.Shared = 1; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); c.Shared++; }", "Unknown")]
    public async Task AVolatileReadIsAFreshSynchronizedValue(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Header + "\n" + Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
