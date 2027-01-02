using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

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
            [System.ThreadStatic] public static volatile bool LocalFlag;
            public bool Stopped => Stop;
        }
        public struct Pair { public volatile int V; }
        public sealed class PairBox { public Pair P; }
        """;

    [TestCase("[DoesNotThrow] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(Cell c) { return c.Shared; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static int M() { return Cell.Total; }", "Proven")]
    [TestCase("[ZeroAllocations] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared + Cell.Total; }", "Proven")]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); while (!c.Stop) { } }", "Proven")]
    [TestCase("[DoesNotThrow] public static bool M(Cell c) { Contract.Requires(c != null); return c.Stopped; }", "Proven")]
    [TestCase("[EnforcePure] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }", "Unknown")]
    [TestCase("[EnforcePure] public static int M() { return Cell.Total; }", "Unknown")]
    [TestCase("[EnforcePure] public static bool M(Cell c) { Contract.Requires(c != null); return c.Stopped; }", "Unknown")]
    [TestCase(
        "[AllowedCapabilities(SharpProofCapability.None)] public static int M(Cell c) { Contract.Requires(c != null); return c.Shared; }",
        "Unknown"
    )]
    [TestCase(
        "[EnforcePure] public static int M(Cell c, int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return c.Shared; }",
        "Proven"
    )]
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
    [TestCase(
        "public static int M(Cell c) { Contract.Requires(c != null && c.Shared > 0); Contract.Ensures(Contract.Result<int>() > 0); return c.Shared; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); c.Shared = 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { c.Shared = 1; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); c.Stop = (c = null) == null; }", "Proven")]
    [TestCase(
        "[DoesNotThrow] public static void M(Cell c, Cell next) { Contract.Requires(c == null && next != null); c.Stop = (c = next) != null; }",
        "Refuted"
    )]
    [TestCase("[DoesNotThrow] public static void M(Cell c) { Contract.Requires(c != null); c.Shared++; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static int M(Pair p) { return p.V; }", "Proven")]
    [TestCase("[DoesNotThrow] public static void M(Pair p) { p.V = 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(PairBox b) { Contract.Requires(b != null); return b.P.V; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(PairBox b) { return b.P.V; }", "Refuted")]
    [TestCase("public static int M(Pair p) { Contract.Ensures(Contract.Result<int>() == 1); p.V = 1; return p.V; }", "Unknown")]
    [TestCase("public static bool M(Pair p) { Contract.Ensures(Contract.Result<bool>()); return p.V == p.V; }", "Unknown")]
    public async Task AVolatileReadIsAFreshSynchronizedValue(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var result = await VerifyAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }

    [TestCase("n", true)]
    [TestCase("c.Value", false)]
    public async Task ThreadStaticVolatileWriteKeepsTheInputAndForgetsHeapFacts(string returned, bool proven)
    {
        var result = await VerifyAsync(
            "public static int M(Cell c, int n) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == n); "
            + "c.Value = n; Cell.LocalFlag = n > 0; return " + returned + "; }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Header + "\n" + Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
