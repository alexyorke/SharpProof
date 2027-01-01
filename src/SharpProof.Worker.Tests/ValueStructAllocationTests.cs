using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ValueStructAllocationTests
{
    private const string Types =
        "using System; using SharpProof.Attributes;\n"
        + "public readonly struct Point { public readonly int X; public readonly int Y; public Point(int x, int y) { X = x; Y = y; } "
        + "public Point Shift(int d) => new Point(X + d, Y); }\n"
        + "public struct Counter { public int N; public Counter(int n) { N = n; } public void Add(int d) { N += d; } }\n"
        + "public readonly struct Outer { public readonly Point P; public Outer(Point p) { P = p; } }\n"
        + "public sealed class Node { public int V; public Node(int v) { V = v; } }\n"
        + "public readonly struct Holder { public readonly Node N; public Holder(int v) { N = new Node(v); } }\n"
        + "public readonly struct Rows { public readonly int[] A; public Rows(int n) { A = new int[3]; } }\n"
        + "public struct Ready { public Node N = new Node(1); public Ready(int ignored) { } }\n"
        + "public interface IShape { int Side(); }\n"
        + "public readonly struct Square : IShape { public readonly int S; public Square(int s) { S = s; } public int Side() => S; }\n"
        + "public static class Kept { public static Holder Empty; public static readonly Holder Full = new Holder(1); public static (string, int) Pair { get; set; } }\n"
        + "public static class Plain { public static Point Origin; public static readonly Point Made = new Point(1, 2); }\n"
        + "public readonly struct Busy { public readonly int L; public Busy(int n) { L = new int[3].Length; } }\n"
        + "public readonly struct Boxes { public readonly int L; public Boxes(object o) { L = 1; } }\n"
        + "public struct Starts { public int L = new int[3].Length; public Starts(int n) { } }\n"
        + "public static class WithBody { public static readonly Busy V = new Busy(1); }\n"
        + "public static class WithArgument { public static readonly Boxes V = new Boxes(new Node(1)); }\n"
        + "public static class WithBox { public static readonly Boxes V = new Boxes(1); }\n"
        + "public static class WithField { public static readonly Starts V = new Starts(1); }\n"
        + "public static class Shared { public static readonly int[] Table = new int[4]; }\n";

    [TestCase("public static int? M(int x) { return x; }")]
    [TestCase("public static int M(int x) { int? n = x; return n.HasValue ? n.Value : 0; }")]
    [TestCase("public static int? M(int x) { if (x > 0) return x; return null; }")]
    [TestCase("public static Point M(int x) { return new Point(x, 1); }")]
    [TestCase("public static Point M(int x) { return new Point(x, 1).Shift(2); }")]
    [TestCase("public static Point M(int x) { return default; }")]
    [TestCase("public static Point? M(int x) { return new Point(x, 1); }")]
    [TestCase("public static Outer M(int x) { return new Outer(new Point(x, 2)); }")]
    [TestCase("public static int M(int x) { var c = new Counter(x); c.Add(1); c.N = 4; return c.N; }")]
    [TestCase("public static (int, int) M(int x) { return (x, 1); }")]
    [TestCase("public static int M(int x) { Counter c = default; c.N = x; return c.N; }")]
    [TestCase("public static int M(int x) { return Plain.Made.X; }")]
    [TestCase("public static int M(int x) { return Plain.Origin.X; }")]
    public async Task MakingAStructValueAllocatesNothing(string member)
    {
        var result = await ResultAsync("[ZeroAllocations] " + member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static object M(int x) { return new Point(x, 1); }")]
    [TestCase("public static object M(int x) { int? n = x; return n; }")]
    [TestCase("public static IShape M(int x) { return new Square(x); }")]
    [TestCase("public static bool M(int x) { object o = new Counter(x); return o is Counter; }")]
    [TestCase("public static Holder M(int x) { return new Holder(x); }")]
    [TestCase("public static Rows M(int x) { return new Rows(x); }")]
    [TestCase("public static Ready M(int x) { return new Ready(x); }")]
    [TestCase("public static Node M(int x) { var p = new Point(x, 1); return new Node(p.X); }")]
    [TestCase("public static Point M(int x) { var n = new Node(x); return new Point(n.V, 1); }")]
    [TestCase("public static Point[] M(int x) { return new[] { new Point(x, 1) }; }")]
    [TestCase("public static Func<int> M(int x) { var p = new Point(x, 1); return () => p.X; }")]
    [TestCase("public static string M(int x) { var p = new Point(x, 1); return \"a\" + p.X; }")]
    [TestCase("public static string M(int x) { return new Point(x, 1).ToString(); }")]
    [TestCase("public static bool M(int x) { return new Point(x, 1).Equals(new Point(x, 1)); }")]
    [TestCase("public static int M(int x) { int? n = null; if (x > 0) n = x; return n.Value; }")]
    [TestCase("public static Point M(int x) { return new Point(x, 1); } static readonly int[] Table = new int[4];")]
    [TestCase("public static Point M(int x) { return new Point(Shared.Table.Length, x); }")]
    [TestCase("public static Point M(int x) { return new Point(x / (x - 1), 1); }")]
    [TestCase("public static int M(int x) { return WithBody.V.L; }")]
    [TestCase("public static int M(int x) { return WithArgument.V.L; }")]
    [TestCase("public static int M(int x) { return WithBox.V.L; }")]
    [TestCase("public static int M(int x) { return WithField.V.L; }")]
    [TestCase("public static Node M(int x) { return Kept.Empty.N; }")]
    [TestCase("public static Node M(int x) { return Kept.Full.N; }")]
    [TestCase("public static int M(int x) { return Kept.Pair.Item2; }")]
    [TestCase("public static void M(Holder x) { Kept.Empty = x; }")]
    [TestCase("public static Node M(int x) { return Own.N; } static Holder Own;")]
    public async Task AHeapAllocationNextToAStructValueIsStillCounted(string member)
    {
        var result = await ResultAsync("[ZeroAllocations] " + member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)] public static Point M(int x) { return new Point(x, 1); }", true)]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)] public static Holder M(int x) { return new Holder(x); }", false)]
    [TestCase("[EnforcePure] public static Point M(int x) { return new Point(x, 1); }", true)]
    [TestCase("static int s; [EnforcePure] public static Point M(int x) { s = x; return new Point(x, 1); }", false)]
    public async Task OtherEffectClaimsKeepTheirMeaning(string member, bool proven)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Outcome + "/" + result.Reason);
    }

    [TestCase("ResourceMetric.ArrayAllocations, 0", "public static Rows M(int x) { return new Rows(x); }")]
    [TestCase("ResourceMetric.AllocatedElements, 2", "public static Rows M(int x) { return new Rows(x); }")]
    [TestCase("ResourceMetric.ArrayAllocations, 0", "public static Point[] M(int x) { return new[] { new Point(x, 1) }; }")]
    [TestCase("ResourceMetric.AllocatedBytes, 0", "public static Holder M(int x) { return new Holder(x); }")]
    [TestCase("ResourceMetric.AllocatedBytes, 0", "public static object M(int x) { return new Point(x, 1); }")]
    public async Task AResourceBoundStillSeesWhatAStructHolds(string bound, string member)
    {
        var result = await ResultAsync("[ResourceUpperBound(" + bound + ")] " + member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.StartsWith("M:C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
