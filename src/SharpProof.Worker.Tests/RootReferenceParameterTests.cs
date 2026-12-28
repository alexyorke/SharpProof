using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A claimed method's own ref or out parameter of a scalar or reference type
// is the caller's storage. A store to it is an argument write that forgets
// memory and every other by-reference parameter, since the caller may pass a
// field, an element, or one variable twice. The parameter keeps its own
// stored value until another write.
[TestFixture]
public sealed class RootReferenceParameterTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public struct Opaque<T> { public int Field; }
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
    // A type-parameter value is opaque but can be stored and returned.
    [TestCase(
        "[DoesNotThrow] public static bool M<T>(T x, bool ok, out T v) where T : class { if (ok) { v = x; return true; } v = null; return false; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M<T>(T x, out T v) { v = x; return true; }")]
    [TestCase("[ZeroAllocations] public static void M<T>(ref T a, ref T b) { var t = a; a = b; b = t; }")]
    [TestCase("[DoesNotThrow] public static Opaque<int> M(ref Opaque<int> x) => x;")]
    [TestCase("[DoesNotThrow] public static void M(ref Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static void M(out Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static void M(ref Opaque<int> x, Opaque<int> y) { S.SetOpaque(ref x, y); }")]
    // The parameter keeps its own store, even if it is an element of the array.
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { x = 0; return a != null && a.Length > 0 ? a[x] : 0; }")]
    // A source callee shares the parameter itself: its stores are the
    // root's stores.
    [TestCase("[DoesNotThrow] public static void M(ref int x) { S.Bump(ref x); }")]
    [TestCase("[DoesNotThrow] public static bool M(int x, out int half) { return S.TryHalf(x, out half); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { S.Set(ref x, 0); return a != null && a.Length > 0 ? a[x] : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(in int x) { return S.Read(x); }")]
    [TestCase("[DoesNotThrow] public static void M(ref int x) { S.Twice(ref x); }")]
    [TestCase("[DoesNotThrow] public static int M(in int number, out int remainder) { return S.Mapped(number, 100, out remainder); }")]
    [TestCase("[ZeroAllocations] public static void M(ref int a, ref int b) { S.Set(ref a, 1); S.Set(ref b, 2); }")]
    // A modeled struct held by ref: a store replaces the whole value, and
    // fields are read from the value the reference holds.
    [TestCase("[DoesNotThrow] public static void M(ref Cell x, Cell y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x) { return x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, Cell y) { x = y; return x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x) { x = default; return 1 / (x.Number + 1); }")]
    // An out modeled struct is the same storage, assigned before any read.
    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x = default; }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell x, Cell y) { x = y; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x) { x = default; return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static int M(int v, out Cell x) { x = new Cell(v); return v; }")]
    [TestCase("[DoesNotThrow] public static void M(int v, out Cell x) { S.TryCell(v, out x); }")]
    [TestCase("[DoesNotThrow] public static int M(in int x, bool b) { if (x != 1) return 0; return 1 / x.CompareTo(b ? 0 : -1); }")]
    [TestCase("[DoesNotThrow] public static void M(out int? x) { x = null; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x) { x = 1; return 1 / (x.HasValue ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(in int? x) { return x.GetValueOrDefault(); }")]
    [TestCase("[DoesNotThrow] public static int M(ref int? x) { x = 1; return x.GetValueOrDefault((x = null) ?? 2); }")]
    public async Task ReferenceParametersAreModeled(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A modeled struct held by ref is caller storage. The caller may pass a
    // field of the struct as another ref parameter, so a store to either
    // changes the other; an opaque call may store to it; and a member called
    // on it runs on the caller's storage, not on a copy taken at the call.
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, ref int n) { n = 1; x = default; return 1 / n; }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, System.Action a) { x = default; a(); return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static int M(ref Cell x, System.Action a) { x = default; return 1 / (x.Peek(a) + 1); }")]
    [TestCase("[DoesNotThrow] public static void M(ref Cell x) { x.Number = 1; }")]
    // The argument write forgets memory. The nullable wrapper stays non-null
    // but the verifier can lose the payload stored in it.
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
    [TestCase("[EnforcePure] public static void M(ref int? x) { x++; }")]
    public async Task ModeledReferenceStoresAreNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The same for an out struct, on either exit. These bodies lower: the
    // solver finds a candidate failure that replay cannot confirm or does.
    [TestCase("[DoesNotThrow] public static int M(out Cell x, ref int n) { n = 1; x = default; return 1 / n; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, out Cell y) { x = new Cell(1); y = default; return 1 / x.Number; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, ref Cell y) { x = new Cell(1); y = default; return 1 / x.Number; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(out Cell x, Cell[] a) { x = new Cell(1); if (a != null && a.Length > 0) { a[0] = default; } return 1 / x.Number; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, System.Action a) { x = new Cell(1); a(); return 1 / x.Number; }")]
    [TestCase("[EnforcePure] public static void M(out Cell x) { x = default; }")]
    [TestCase("[EnforcePure] public static void M(int v, out Cell x) { S.TryCell(v, out x); }")]
    public async Task ModeledOutStoresAreNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable), "the member must lower");
    }

    // A store into one field, or a member called on the storage, is not
    // modeled. No postcondition of a method with an out struct is checked.
    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x = default; x.Number = 1; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x) { x = default; x.Number = -1; return 1 / (x.Number + 1); }")]
    [TestCase("[DoesNotThrow] public static void M(out Cell x) { x.Number = 1; }")]
    [TestCase("[DoesNotThrow] public static int M(out Cell x, System.Action a) { x = new Cell(1); return 1 / x.Peek(a); }")]
    [TestCase("public static void M(out Cell x) { Contract.Ensures(Contract.ValueAtReturn(out x).Number == 1); x = new Cell(1); }")]
    [TestCase("public static void M(out Cell x) { Contract.Ensures(Contract.ValueAtReturn(out x).Number == 2); x = new Cell(1); }")]
    [TestCase("public static int M(out Cell x) { Contract.Ensures(Contract.Result<int>() == 0); x = default; return 1; }")]
    public async Task UnmodeledOutStructUsesAreNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    // M(ref v, ref v, a) makes x five; M(ref S.F, a) does the same through a
    // static store; a store through the parameter writes the caller's state.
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
    // A by-reference opaque struct can be caller state, and another
    // by-reference parameter can name a field inside that same struct.
    [TestCase("[EnforcePure] public static void M(ref Opaque<int> x, Opaque<int> y) { x = y; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Opaque<int> x, ref int field, Opaque<int> replacement) { field = 1; x = replacement; return 1 / field; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref Opaque<int> x, ref int field, Opaque<int> replacement) { field = 1; S.SetOpaque(ref x, replacement); return 1 / field; }"
    )]
    // A root's by-reference parameter is not forwarded to a copy-backed
    // callee: M(ref v, ref v) makes a and b one variable, and a is 1.
    [TestCase("[DoesNotThrow] public static int M(ref int x, ref int y) { return S.Split(ref x, ref y); }")]
    [TestCase("[EnforcePure] public static void M(ref int x) { S.Bump(ref x); }")]
    [TestCase("[EnforcePure] public static bool M(int x, out int half) { return S.TryHalf(x, out half); }")]
    // The same aliases through a callee that shares the parameter:
    // M(ref v, ref v, a), M(ref S.F, a) and M(in S.F, a) index a[5].
    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, ref int y, int[] a) { S.Set(ref x, 0); S.Set(ref y, 5); return a != null && a.Length == 1 ? a[x] : 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref int x, int[] a) { S.ZeroThenStore(ref x); return a != null && a.Length == 1 ? a[x] : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(in int x, int[] a) { return S.StoreThenIndex(x, a); }")]
    // A callee that shares the parameter shares it again with its own callee.
    [TestCase("[DoesNotThrow] public static int M(ref int x, int[] a) { S.Through(ref x); return a != null && a.Length == 1 ? a[x] : 0; }")]
    [TestCase("[EnforcePure] public static void M(ref int x) { S.Twice(ref x); }")]
    [TestCase("[EnforcePure] public static bool M(int x, out int half) { half = x / 2; return x % 2 == 0; }")]
    // A framework call that writes the root's own by-reference parameter is an
    // unknown call: it forgets the parameter and every other one.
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
        System.ArgumentNullException.ThrowIfNull(member);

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
    [TestCase("[DoesNotThrow] public static void M(ref int[] a) { a = new int[1]; a[1] = 0; }")]
    // The callee writes a zero cell under one branch.
    [TestCase("[DoesNotThrow] public static int M(int v, out Cell x) { S.TryCell(v, out x); return 10 / x.Number; }")]
    public async Task FaultsAfterReferenceStoresAreRefuted(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // A postcondition on a method with an out parameter still needs a body
    // that touches no memory: the out argument may be the field it reads.
    [TestCase("public static int M(out int x) { Contract.Ensures(Contract.Result<int>() == 0); x = 0; return S.F * 0; }")]
    public async Task OutParameterClausesKeepTheMemoryFreeRule(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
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
