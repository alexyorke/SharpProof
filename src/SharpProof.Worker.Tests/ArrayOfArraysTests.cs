using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An array of arrays is a reference like any other array, whatever the rank of each level,
// where it is stored, and how the value was obtained.
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ArrayOfArraysTests
{
    private const string Types = """
        using System;
        using System.Collections.Generic;
        using SharpProof.Attributes;
        public sealed class Piece
        {
            public bool[][,] Rotations;
            public int[,][] Cells;
            public volatile int[][,] Shared;
            public int[][,] Levels { get; set; }
            public static int[][,] Table;
        }
        public sealed class Board(int[][,] layers)
        {
            [EnforcePure] public bool M() { return layers == null; }
        }
        """;

    [TestCase("public static int M(Piece p) { Contract.Requires(p != null && p.Rotations != null); Contract.Ensures(Contract.Result<int>() == p.Rotations.Length); return p.Rotations.Length; }")]
    [TestCase("public static int M(Piece p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<int>() == 3); p.Rotations = new bool[3][,]; return p.Rotations.Length; }")]
    [TestCase("public static int M(Piece p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<int>() == 3); p.Levels = new int[3][,]; return p.Levels.Length; }")]
    [TestCase("public static bool M(Piece p, int[,][] cells) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<bool>()); p.Cells = cells; return p.Cells == cells; }")]
    [TestCase("public static bool M(Piece a, bool[][,] r) { Contract.Requires(a != null); Contract.Ensures(Contract.Result<bool>()); var b = a; a.Rotations = r; return b.Rotations == r; }")]
    [TestCase("[EnforcePure] public static bool[][,] M(Piece p) { return p.Rotations; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][][] a ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][,] a ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { if (o is not int[][]) { return 0; } var rows = (int[][])o; return rows.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { var rows = o as int[][]; return rows == null ? 0 : rows.Length; }")]
    [TestCase("[DoesNotThrow, EnforcePure] public static bool M(object[][] rows) { if (rows != null) { return true; } return (string[][])rows == null && rows as string[][] == null; }")]
    [TestCase("[DoesNotThrow, EnforcePure] public static bool M(object[][] rows) { if (rows != null) { return true; } return (IList<string[]>)rows == null; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); object[][] rows = new object[1][]; try { _ = (string[][])rows; return false; } catch (InvalidCastException) { return true; } }")]
    [TestCase("[DoesNotThrow, EnforcePure] public static IEnumerable<int[,]> M(int[][,] levels) { return levels; }")]
    [TestCase("public static int[][,] Keep(int[][,] v) => v; public static bool M(int[][,] v) { Contract.Ensures(Contract.Result<bool>()); return Keep(v) == v; }")]
    public async Task ArraysOfArraysAreProven(string member)
    {
        await AssertOutcomeAsync("public static class C { " + member + " }", static outcome => outcome == WorkerClaimOutcome.Proven);
    }

    [TestCase("public static bool M(Piece a, Piece b) { Contract.Requires(a != null && b != null); Contract.Ensures(Contract.Result<bool>()); a.Rotations = new bool[1][,]; b.Rotations = new bool[2][,]; return a.Rotations.Length == 1; }")]
    [TestCase("public static bool M(Piece p, Action act) { Contract.Requires(p != null && act != null); Contract.Ensures(Contract.Result<bool>()); var before = p.Rotations; act(); return p.Rotations == before; }")]
    [TestCase("public static bool M(Action act) { Contract.Requires(act != null); Contract.Ensures(Contract.Result<bool>()); var before = Piece.Table; act(); return Piece.Table == before; }")]
    [TestCase("public static bool M(int[][,] a, int[][,] b, int[,] x, int[,] y) { Contract.Requires(a != null && b != null && a.Length > 0 && b.Length > 0); Contract.Ensures(Contract.Result<bool>()); a[0] = x; b[0] = y; return a[0] == x; }")]
    [TestCase("[EnforcePure] public static void M(Piece p, bool[][,] r) { p.Rotations = r; }")]
    [TestCase("[EnforcePure] public static void M(Piece p, bool[,] r) { p.Rotations[0] = r; }")]
    [TestCase("[EnforcePure] public static void M(object o) { ((int[][])o)[0] = null; }")]
    [TestCase("[DoesNotThrow] public static int M(object[][] rows) { return ((string[][])rows).Length; }")]
    [TestCase("[DoesNotThrow] public static bool M(object[][] rows) { return (IList<string[]>)rows != null; }")]
    [TestCase("[EnforcePure] public static void M(object[][] rows) { ((string[][])rows)[0] = null; }")]
    [TestCase("public static bool M(object[][] rows) { Contract.Ensures(Contract.Result<bool>()); var s = (string[][])rows; if (s == null || s.Length == 0 || rows == null || rows.Length == 0) return true; var before = rows[0]; s[0] = null; return rows[0] == before; }")]
    [TestCase("[EnforcePure] public static void M(object o) { var rows = (int[][,])o; rows[0][0, 0] = 1; }")]
    [TestCase("[EnforcePure] public static void M(int[][,] v) { Piece.Table = v; }")]
    [TestCase("[DoesNotThrow] public static int M(Piece p) { return p.Rotations.Length; }")]
    [TestCase("[DoesNotThrow] public static bool M(object o) { var rows = (int[][,])o; return true; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { if (o is int[][]) { return 0; } var rows = (int[][])o; return rows.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][][] a ? a[0].Length : 0; }")]
    [TestCase("[DoesNotThrow] public static void M(string[][,] s) { if (s == null || s.Length == 0) return; object[][,] o = s; o[0] = new object[1, 1]; }")]
    [TestCase("[DoesNotThrow] public static void M(object[][,] o) { if (o == null || o.Length == 0) return; o[0] = new object[1, 1]; }")]
    [TestCase("public static bool M(int[][] v) { Contract.Requires(v != null); Contract.Ensures(!Contract.Result<bool>()); object o = v; return o is uint[][]; }")]
    [TestCase("public static bool M(object o) { Contract.Ensures(!Contract.Result<bool>()); return o is int[][,]; }")]
    [TestCase("public static int M(object o) { Contract.Ensures(Contract.Result<int>() == 0); return o is int[][,] a ? a.Length : 0; }")]
    [TestCase("[ZeroAllocations] public static object M() { return new int[2][,]; }")]
    [TestCase("[ZeroAllocations] public static IEnumerable<int[]> M(int[] row) { return new int[][] { row }; }")]
    [TestCase("public static bool M(object o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<bool>()); var a = o as int[][]; var b = o as int[][]; return a == b; }")]
    [TestCase("public static bool M(string[][,] s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<bool>()); object[][,] o = s; return o.Length == 0; }")]
    [TestCase("public static bool M(List<int[][,]> l) { Contract.Requires(l != null && l.Count > 0); Contract.Ensures(Contract.Result<bool>()); return l[0] == null; }")]
    [TestCase("public static bool M(int[][,] v, int[,] x) { Contract.Requires(v != null && v.Length > 0); Contract.Ensures(Contract.Result<bool>()); var before = v[0]; IEnumerable<int[,]> e = v; v[0] = x; return v[0] == before; }")]
    [TestCase("public static bool M(int[][] v, int[] x) { Contract.Requires(v != null && v.Length > 0); Contract.Ensures(Contract.Result<bool>()); var before = v[0]; object o = v; ((int[][])o)[0] = x; return v[0] == before; }")]
    [TestCase("static readonly int[][] Rows = new int[2][]; public static bool M(Action a) { Contract.Ensures(Contract.Result<bool>()); return Rows[0] != null; }")]
    [TestCase("[DoesNotThrow] public static object M(int n) { return new int[n][]; }")]
    [TestCase("[DoesNotThrow] public static int M(object[] data) { int n = 0; if (data == null) return n; foreach (int[][] k in data) { n = 1; } return n; }")]
    [TestCase("[DoesNotThrow] public static void M(string[][] s) { if (s == null || s.Length == 0 || s[0] == null || s[0].Length == 0) return; object[][] o = s; o[0][0] = new object(); }")]
    [TestCase("[DoesNotThrow] public static void M(object s) { if (s is object[][] o && o.Length > 0) { var row = o[0]; if (row != null && row.Length > 0) row[0] = new object(); } }")]
    [TestCase("public static bool M(int[][] v) { Contract.Ensures(Contract.Result<bool>()); if (v == null || v.Length == 0 || v[0] == null || v[0].Length == 0) return true; int before = v[0][0]; object o = v; ((int[][])o)[0][0] = before + 1; return v[0][0] == before; }")]
    [TestCase("public static bool M(int[][] v) { Contract.Ensures(Contract.Result<bool>()); if (v == null || v.Length == 0 || v[0] == null || v[0].Length == 0) return true; var inner = v[0]; int before = inner[0]; object o = v; var rows = (int[][])o; rows[0][0] = before + 1; return inner[0] == before; }")]
    [TestCase("public static bool M(int[][] v) { Contract.Ensures(Contract.Result<bool>()); if (v == null || v.Length == 0 || v[0] == null || v[0].Length == 0) return true; var inner = v[0]; int before = inner[0]; if (((object)v) is int[][] rows && rows.Length > 0 && rows[0] != null && rows[0].Length > 0) { rows[0][0] = before + 1; } return inner[0] == before; }")]
    [TestCase("public static bool M(string[][] v) { Contract.Ensures(Contract.Result<bool>()); if (v == null || v.Length == 0 || v[0] == null || v[0].Length == 0) return true; var inner = v[0]; if (inner[0] == null) return true; object[][] o = v; o[0][0] = null; return inner[0] != null; }")]
    [TestCase("[EnforcePure] public static void M(int[][] v) { var s = v[0..1]; s[0][0] = 1; }")]
    [TestCase("public static bool M(int[][] v) { Contract.Requires(v != null && v.Length > 1); Contract.Ensures(Contract.Result<bool>()); var s = v[1..]; return s.Length == v.Length; }")]
    public async Task UnsafeClaimsAboutArraysOfArraysAreNotProven(string member)
    {
        await AssertOutcomeAsync("public static class C { " + member + " }", static outcome => outcome != WorkerClaimOutcome.Proven, lowered: true);
    }

    [TestCase("public static bool M(Piece p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<bool>()); return p.Shared == p.Shared; }")]
    [TestCase("public static bool M(int[][,] v) { Contract.Requires(v != null); Contract.Ensures(Contract.Result<bool>()); int[][,] before = v; System.Array.Resize(ref v, 5); return v == before; }")]
    public async Task VolatileAndResizedArraysOfArraysAreNotProven(string member)
    {
        await AssertOutcomeAsync("public static class C { " + member + " }", static outcome => outcome != WorkerClaimOutcome.Proven, lowered: false);
    }

    [Test]
    public async Task ACapturedArrayOfArraysParameterReadIsPure()
    {
        await AssertOutcomeAsync("", static outcome => outcome == WorkerClaimOutcome.Proven, "Board.M");
    }

    private static async Task AssertOutcomeAsync(string members, Func<WorkerClaimOutcome, bool> expected, string callable = "C.M", bool lowered = true)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "\n" + members + "\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), response.FailureReason.ToString());
        var claims = response.Manifest.Claims.Where(claim => claim.CallableId.Contains(callable, StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect).ToArray();
        Assert.That(claims, Is.Not.Empty);
        foreach (var claim in claims)
        {
            var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
            if (lowered)
            {
                Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
                if (claim.EffectContractKind != WorkerEffectContractKind.ZeroAllocations)
                {
                    var target = project.Snapshot.Callables.Single(entry => entry.Entry.CallableId == claim.CallableId);
                    Assert.That(target.Total?.IsBodyAbstraction, Is.False, $"{target.FailureReason} {target.Diagnostic?.Code}");
                }
            }
            Assert.That(expected(result.Outcome), Is.True, claim.Kind + "/" + result.Outcome + "/" + result.Reason);
        }
    }
}
