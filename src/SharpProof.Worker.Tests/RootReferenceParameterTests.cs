using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class RootReferenceParameterTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public struct Opaque<T> { public int Field; }
        public sealed class Box { public int Number; }
        public readonly struct Link { public readonly Box Target; public Link(Box target) { Target = target; } }
        public struct Cell { public int Number; public Cell(int number) { Number = number; } public readonly int Peek(System.Action a) { a(); return Number; } }
        public static class S
        {
            public static int F;
            public static bool TryCell(int x, out Cell cell) { if (x > 0) { cell = new Cell(x); return true; } cell = default; return false; }
            public static void Bump(ref int x) { x = x + 1; }
            public static int Split(ref int a, ref int b) { a = 0; b = 1; return 1 / (a - 1); }
            public static bool TryHalf(int x, out int half) { half = x / 2; return x % 2 == 0; }
            public static void Set(ref int x, int value) { x = value; }
            public static void SetOpaque(ref Opaque<int> x, Opaque<int> value) { x = value; }
            public static void ZeroThenStore(ref int x) { x = 0; F = 5; }
            public static void Twice(ref int x) { Bump(ref x); Bump(ref x); }
            public static void Through(ref int x) { ZeroThenStore(ref x); }
            public static int Mapped(in int number, in int divisor, out int remainder) { remainder = number % divisor; return number / divisor; }
            public static int Read(in int x) { return x; }
            public static int StoreThenIndex(in int x, int[] a) { if (x != 0 || a == null || a.Length != 1) { return 0; } F = 5; return a[x]; }
        }
        """;

    [TestCase(
        "[DoesNotThrow] public static bool M(int x, out int half) { if (x % 2 != 0) { half = 0; return false; } half = x / 2; return true; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(ref int x) { x = x + 1; }")]
    [TestCase("[DoesNotThrow] public static void M(ref int x) { x++; x += 2; }")]
    [TestCase("[ZeroAllocations] public static void M(ref int a, ref int b) { var t = a; a = b; b = t; }")]
    [TestCase("[DoesNotThrow] public static void M(ref string s) { s = null; }")]
    [TestCase("[DoesNotThrow] public static int M(int x, out bool even) { even = x % 2 == 0; return x; }")]
    [TestCase(
        "[DoesNotThrow] public static bool M(string[] a, out string v) { if (a != null && a.Length > 0) { v = a[0]; return true; } v = null; return false; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M<T>(T x, bool ok, out T v) where T : class { if (ok) { v = x; return true; } v = null; return false; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M<T>(T x, out T v) { v = x; return true; }")]
    [TestCase("[ZeroAllocations] public static void M<T>(ref T a, ref T b) { var t = a; a = b; b = t; }")]
    [TestCase("[DoesNotThrow] public static Opaque<int> M(ref Opaque<int> x) => x;")]
    [TestCase("[DoesNotThrow] public static void M(ref Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static void M(out Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static void M(ref Opaque<int> x, Opaque<int> y) { S.SetOpaque(ref x, y); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { x = 0; return a != null && a.Length > 0 ? a[x] : 0; }")]
    [TestCase("[DoesNotThrow] public static void M(ref int x) { S.Bump(ref x); }")]
    [TestCase("[DoesNotThrow] public static bool M(int x, out int half) { return S.TryHalf(x, out half); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { S.Set(ref x, 0); return a != null && a.Length > 0 ? a[x] : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(in int x) { return S.Read(x); }")]
    [TestCase("[DoesNotThrow] public static void M(ref int x) { S.Twice(ref x); }")]
    [TestCase("[DoesNotThrow] public static int M(in int number, out int remainder) { return S.Mapped(number, 100, out remainder); }")]
    [TestCase("[ZeroAllocations] public static void M(ref int a, ref int b) { S.Set(ref a, 1); S.Set(ref b, 2); }")]
    [TestCase("[DoesNotThrow] public static void M(ref Cell x, Cell y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x) { return x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, Cell y) { x = y; return x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x) { x = default; return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x = default; }")]
    [TestCase("[DoesNotThrow] public static void M(out dynamic x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static object M(out dynamic x, object value) { x = value; return x; }")]
    [TestCase("[DoesNotThrow] public static void M(ref dynamic x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static object M(ref dynamic x, object value) { x = value; return x; }")]
    [TestCase("[DoesNotThrow] public static object M(ref dynamic x) => x;")]
    [TestCase("[DoesNotThrow] public static void M(in dynamic x) { }")]
    [TestCase("[DoesNotThrow] public static object M(in dynamic x) => x;")]
    [TestCase("[DoesNotThrow] public static object M(ref readonly dynamic x) => x;")]
    [TestCase("[DoesNotThrow] public static void M(out int[][] x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static void M(out int[][] x, int[][] value) { x = value; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int[][] x) { x = new int[2][]; return x.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(in int[][] x) => x != null ? x.Length : 0;")]
    [TestCase("[DoesNotThrow] public static void M(out int[][][] x) { x = []; }")]
    [TestCase("[DoesNotThrow] public static void M(ref int[,][] x, int[,][] value) { x = value; }")]
    [TestCase("[DoesNotThrow] public static void M(out dynamic[] x) { x = []; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int x) { x = 1; return new int[x][]; }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell x, Cell y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x) { x = default; return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static int M(int v, out Cell x) { x = new Cell(v); return v; }")]
    [TestCase("[DoesNotThrow] public static void M(int v, out Cell x) { S.TryCell(v, out x); }")]
    [TestCase("[DoesNotThrow] public static int M(in int x, bool b) { if (x != 1) return 0; return 1 / x.CompareTo(b ? 0 : -1); }")]
    [TestCase("[DoesNotThrow] public static void M(out int? x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x) { x = 1; return 1 / (x.HasValue ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(in int? x) { return x.GetValueOrDefault(); }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell? x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static int M(in Cell? x) => x.HasValue ? x.Value.Number : 0;")]
    [TestCase("[DoesNotThrow] public static int M(ref readonly Cell? x) => x.HasValue ? x.Value.Number : 0;")]
    [TestCase("[DoesNotThrow] public static Box M(in Cell Number) => new Box { Number = Number.Number };")]
    [TestCase("[DoesNotThrow] public static Box M(ref readonly Cell Number) => new Box { Number = Number.Number };")]
    [TestCase("[DoesNotThrow] public static Box M(in int? Number) => new Box { Number = Number ?? 0 };")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell? x) { x = new Cell(1); return x.Value.Number; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Cell? x, ref Cell? y) { x = new Cell(1); var copy = x; y = null; return copy.Value.Number; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(ref int? x) { x = 1; return x.GetValueOrDefault((x = null) ?? 2); }")]
    public async Task ReferenceParametersAreModeled(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(ref Cell x, ref int n) { n = 1; x = default; return 1 / n; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, System.Action a) { x = default; a(); return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, System.Action a) { x = default; return 1 / (x.Peek(a) + 1); }")]
    [TestCase("[DoesNotThrow] public static void M(ref Cell x) { x.Number = 1; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x) { x = 1; return 1 / x.GetValueOrDefault(); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x, ref int? y) { x = 1; y = null; return 1 / x.GetValueOrDefault(); }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int? x, ref int? y) { x = 1; try { y = null; throw new System.Exception(); } catch { return 1 / x.GetValueOrDefault(); } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(in int? x, ref int? y) { if (x != 1) return 0; y = null; return 1 / x.GetValueOrDefault(); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(in int? x, ref int? y) { if (x != 1) return 0; return 1 / x.GetValueOrDefault((y = null) ?? 0); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int? x, int?[] a) { x = 1; if (a != null && a.Length > 0) a[0] = null; return 1 / x.GetValueOrDefault(); }"
    )]
    [TestCase("[DoesNotThrow] public static int M(ref int? x, System.Action f) { x = 1; f(); return 1 / x.GetValueOrDefault(); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x, ref int? y) { x = 1; return 1 / x.GetValueOrDefault((y = null) ?? 0); }")]
    [TestCase("[EnforcePure] public static void M(out int? x) { x = null; }")]
    [TestCase("[EnforcePure] public static void M(out Cell? x) { x = null; }")]
    [TestCase("[EnforcePure] public static void M(ref Cell? x) { x = new Cell(1); }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell? x, ref Cell? y) { x = new Cell(1); y = null; return x.Value.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(in Cell? x, ref Cell? y) { if (!x.HasValue) return 0; y = null; return x.Value.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell? x, ref int n) { n = 1; x = null; return 1 / n; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(in Link? link, Box alias) { if (!link.HasValue || link.Value.Target == null || "
            + "alias == null || link.Value.Target.Number != 1) return 0; alias.Number = 0; return 1 / link.Value.Target.Number; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Cell? x, Cell?[] cells) { x = new Cell(1); "
            + "if (cells != null && cells.Length > 0) cells[0] = null; return x.Value.Number; }"
    )]
    [TestCase("[EnforcePure] public static void M(ref int? x) { x++; }")]
    [TestCase("[EnforcePure] public static void M(ref dynamic x) { x.Run(); }")]
    public async Task ModeledReferenceStoresAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(out Cell x, ref int n) { n = 1; x = default; return 1 / n; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, out Cell y) { x = new Cell(1); y = default; return 1 / x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, ref Cell y) { x = new Cell(1); y = default; return 1 / x.Number; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(out Cell x, Cell[] a) { x = new Cell(1); if (a != null && a.Length > 0) { a[0] = default; } return 1 / x.Number; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, System.Action a) { x = new Cell(1); a(); return 1 / x.Number; }")]
    [TestCase("[EnforcePure] public static void M(out Cell x) { x = default; }")]
    [TestCase("[EnforcePure] public static void M(out dynamic x, object value) { x = value; }")]
    [TestCase("[EnforcePure] public static void M(ref dynamic x) { x = null; }")]
    [TestCase("[EnforcePure] public static void M(ref dynamic x, object value) { x = value; }")]
    [TestCase("[DoesNotThrow] public static int M(ref object other, ref dynamic x) { other = new object(); x = null; return other.GetHashCode(); }")]
    [TestCase("[DoesNotThrow] public static int M(ref dynamic x, System.Action a) { x = new object(); a(); return x.GetHashCode(); }")]
    [TestCase("[DoesNotThrow] public static object M(ref dynamic x) => x + 1;")]
    [TestCase("[DoesNotThrow] public static void M(ref dynamic x) { x.Foo(); }")]
    [TestCase("[EnforcePure] public static void M(out int[][] x) { x = null; }")]
    [TestCase("[EnforcePure] public static void M(ref int[][] x, int[][] other) { x = other; }")]
    [TestCase("[EnforcePure] public static void M(out int[][][] x) { x = null; }")]
    [TestCase("[EnforcePure] public static void M(out dynamic[] x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int[][] a, out int[][] b) { a = new int[1][]; b = null; return a.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(ref object other, out dynamic x) { other = new object(); x = null; return other.GetHashCode(); }")]
    [TestCase("[EnforcePure] public static void M(ref dynamic x, object value) { x = value; }")]
    [TestCase("[DoesNotThrow] public static int M(ref object other, ref dynamic x) { other = new object(); x = null; return other.GetHashCode(); }")]
    [TestCase("[DoesNotThrow] public static int M(in dynamic x, ref object y) { if (x == null) return 0; y = null; return 1 / (x == null ? 0 : 1); }")]
    [TestCase("[EnforcePure] public static void M(int v, out Cell x) { S.TryCell(v, out x); }")]
    public async Task ModeledOutStoresAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable), "the member must lower");
    }

    // Every member here can throw when the caller passes overlapping storage.
    [TestCase("[DoesNotThrow] public static int[][] M(ref int x, int[][] rows) { if (rows == null || rows.Length != 1 || rows[0] == null || rows[0].Length != 1) return null; x = 1; rows[0][0] = 0; var d = 1 / x; return rows; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int x, int[] row) { if (row == null || row.Length != 1) return null; x = 1; row[0] = 0; var d = 1 / x; return new int[1][]; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[] row, int[][] rows) { row = new int[1]; if (rows != null && rows.Length == 1) rows[0] = null; var n = row.Length; return rows; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[] row, int[][] rows) { if (rows == null || rows.Length != 1) return null; rows[0] = new int[1]; row = null; var n = rows[0].Length; return rows; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[][] a, ref int[][] b) { a = new int[1][]; b = null; var n = a.Length; return null; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(out int[][] a, out int[][] b) { a = new int[1][]; b = null; var n = a.Length; return null; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(in int[][] a, ref int[][] b) { if (a == null) return null; b = null; var n = a.Length; return null; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[][] a, int[][][] cube) { a = new int[1][]; if (cube != null && cube.Length == 1) cube[0] = null; var n = a.Length; return null; }")]
    [TestCase("[DoesNotThrow] public static int[][,] M(ref int[,] a, int[][,] grids) { a = new int[1, 1]; if (grids != null && grids.Length == 1) grids[0] = null; var n = a.Length; return grids; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(out int[][] alias) { var rows = new int[1][]; alias = rows; alias[0] = new int[1]; var d = 1 / (rows[0] == null ? 1 : 0); return rows; }")]
    [TestCase("[DoesNotThrow] public static dynamic[] M(ref dynamic[] a, ref object[] b) { a = new dynamic[1]; b = null; var n = a.Length; return null; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref object a, dynamic[] values) { a = \"x\"; if (values != null && values.Length == 1) values[0] = null; var n = a.GetHashCode(); return null; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[][] a, System.Action act) { a = new int[1][]; act(); var n = a.Length; return null; }")]
    public async Task OverlappingArrayStorageIsNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int[][] M(ref int x, int[][] rows) { x = 1; var d = 1 / x; return rows; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[] row, int[][] rows) { row = new int[1]; var n = row.Length; return rows; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(ref int[][] a, ref int[][] b) { b = null; a = new int[1][]; var n = a.Length; return a; }")]
    [TestCase("[DoesNotThrow] public static int[][] M(out int[][] alias) { var rows = new int[1][]; alias = rows; var n = rows.Length + alias.Length; return rows; }")]
    [TestCase("[DoesNotThrow] public static dynamic[] M(ref dynamic[] a, ref object[] b) { b = null; a = new dynamic[1]; var n = a.Length; return a; }")]
    public async Task ArrayResultsAlongsideReferenceParametersAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x = default; x.Number = 1; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x) { x = default; x.Number = -1; return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x.Number = 1; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, System.Action a) { x = new Cell(1); return 1 / x.Peek(a); }")]
    [TestCase("public static void M(out Cell x) { Contract.Ensures(Contract.ValueAtReturn(out x).Number == 1); x = new Cell(1); }")]
    [TestCase("public static void M(out Cell x) { Contract.Ensures(Contract.ValueAtReturn(out x).Number == 2); x = new Cell(1); }")]
    public async Task UnmodeledOutStructUsesAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, ref int y, int[] a) { x = 0; y = 5; return a != null && a.Length == 1 ? a[x] : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { x = 0; S.F = 5; return a != null && a.Length == 1 ? a[x] : 0; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, int[] a) { x = 0; if (a != null && a.Length == 1) { a[0] = 5; return a[x]; } return 0; }"
    )]
    [TestCase("public static int M(ref int a, ref int b) { Contract.Ensures(Contract.Result<int>() == 1); a = 1; b = 2; return a; }")]
    [TestCase("[EnforcePure] public static void M(out int x) { x = 7; }")]
    [TestCase("[EnforcePure] public static void M<T>(out T x) { x = default; }")]
    [TestCase("[EnforcePure] public static void M(ref Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Opaque<int> x, ref int field, Opaque<int> replacement) { field = 1; x = replacement; return 1 / field; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Opaque<int> x, ref int field, Opaque<int> replacement) { field = 1; S.SetOpaque(ref x, replacement); return 1 / field; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(ref int x, ref int y) { return S.Split(ref x, ref y); }")]
    [TestCase("[EnforcePure] public static void M(ref int x) { S.Bump(ref x); }")]
    [TestCase("[EnforcePure] public static bool M(int x, out int half) { return S.TryHalf(x, out half); }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, ref int y, int[] a) { S.Set(ref x, 0); S.Set(ref y, 5); return a != null && a.Length == 1 ? a[x] : 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, int[] a) { S.ZeroThenStore(ref x); return a != null && a.Length == 1 ? a[x] : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(in int x, int[] a) { return S.StoreThenIndex(x, a); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { S.Through(ref x); return a != null && a.Length == 1 ? a[x] : 0; }")]
    [TestCase("[EnforcePure] public static void M(ref int x) { S.Twice(ref x); }")]
    [TestCase("[EnforcePure] public static bool M(int x, out int half) { half = x / 2; return x % 2 == 0; }")]
    [TestCase(
        "[EnforcePure] public static bool M(System.Collections.Generic.Dictionary<string, int> d, string k, out int v) { return d.TryGetValue(k, out v); }"
    )]
    [TestCase("[EnforcePure] public static void M(ref int x) { System.Threading.Interlocked.Increment(ref x); }")]
    [TestCase(
        "public static int M(ref int x, ref int y) { Contract.Ensures(Contract.Result<int>() == 0); x = 0; System.Threading.Interlocked.Exchange(ref y, 5); return x; }"
    )]
    [TestCase("static int s; [EnforcePure] public static void M() { System.Threading.Interlocked.Increment(ref s); }")]
    [TestCase(
        "[DoesNotThrow] public static int M(in int x, ref int y, bool b) { if (x != 1) return 0; return 1 / x.CompareTo(b ? (y = 0) : -1); }"
    )]
    public async Task CallerVisibleStoresAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ReadonlyComparableReceiverObservesAnAliasedArgumentStore()
    {
        static int Compare(in int x, ref int y)
        {
            return 1 / x.CompareTo(y = 0);
        }
        var input = 1;

        Assert.Throws<DivideByZeroException>(
            new Action(() =>
            {
                _ = Compare(in input, ref input);
            })
        );

        const string member =
            "[DoesNotThrow] public static int M(in int x, ref int y) { if (x != 1) return 0; return 1 / x.CompareTo(y = 0); }";
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(int a, out int q) { q = 10 / a; return q; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell? x) { x = null; return 1 / (x.HasValue ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static void M(ref int[] a) { a = new int[1]; a[1] = 0; }")]
    [TestCase("[DoesNotThrow] public static int M(int v, out Cell x) { S.TryCell(v, out x); return 10 / x.Number; }")]
    public async Task FaultsAfterReferenceStoresAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task ReadingAnAbsentOutStructFindsTheUnreplayableGetterFault()
    {
        var result = await ResultAsync("[DoesNotThrow] public static int M(out Cell? x) { x = null; return x.Value.Number; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
    }

    [TestCase("public static int M(out Cell x) { Contract.Ensures(Contract.Result<int>() == 0); x = default; return 1; }")]
    public async Task RefutedOutStructContractIsRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("public static int M(out int x) { Contract.Ensures(Contract.Result<int>() == 0); x = 0; return S.F * 0; }")]
    public async Task OutParameterClausesUseGeneralAliasingModel(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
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
