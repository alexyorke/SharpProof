using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SpanElementAndFloatingArithmeticTests
{
    private const string Types = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase("[DoesNotThrow] public static double M(double x, double y) { return -x * y / 0.0 % +y - 1; }")]
    [TestCase("[DoesNotThrow] public static float M(float x, int y) { x += y; x *= 2; x++; --x; return x; }")]
    [TestCase("[DoesNotThrow] public static bool M(double x) { return x < 1 || x >= 2 && x <= 3 || x > 4; }")]
    [TestCase("[DoesNotThrow] public static bool M(double x) { return x is < 0 or > 1 and not 2.0; }")]
    [TestCase(
        "[EnforcePure] public static double M(double x) { return Twice(x); } private static double Twice(double x) { return x * 2; }"
    )]
    [TestCase(
        "public static int M(int[] a, Span<int> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0]; return a[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static void M() { Span<byte> s = stackalloc byte[8]; }")]
    [TestCase("[DoesNotThrow] public static void M(int x) { ReadOnlySpan<int> s = stackalloc[] { x, 2 }; }")]
    [TestCase("[DoesNotThrow] public static void M() { Span<byte> s = stackalloc byte[8]; }")]
    [TestCase("[DoesNotThrow] public static void M(int x) { ReadOnlySpan<int> s = stackalloc[] { x, 2 }; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n >= 0 && n <= 64); Span<byte> s = stackalloc byte[n]; }")]
    [TestCase("[DoesNotThrow] public static void M(bool shortForm) { ReadOnlySpan<int> s = stackalloc int[shortForm ? 4 : 8]; }")]
    [TestCase("[DoesNotThrow] public static int M(int n) { Contract.Requires(n >= 0 && n <= 64); Span<char> s = stackalloc char[n++]; return n; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n > 0); Span<byte> s = stackalloc byte[1 / n]; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n >= 0 && n <= 64); Span<decimal> s = stackalloc decimal[n]; }")]
    [TestCase(
        "public static int M(Span<Outer> s, int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0].Sub.X; return a[0]; } public struct Inner { public int X; } public struct Outer { public Inner Sub; public int Y; }"
    )]
    [TestCase(
        "public static int M(Span<Outer> s, int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0].Sub.ReadOnlyRead(); return a[0]; } public struct Inner { public int X; public readonly int ReadOnlyRead() => X; } public struct Outer { public Inner Sub; }"
    )]
    public async Task ArithmeticAndSpanReadsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("s[^(++n)] = ++n;", 2, true)]
    [TestCase("s[^(++n)] += ++n;", 2, true)]
    [TestCase("s[^(++n)]++;", 1, true)]
    [TestCase("s[^(++n)] += ++n;", 1, false)]
    public async Task ImplicitSpanMutationEvaluatesOperandsOnce(string update, int expected, bool proven)
    {
        var result = await ResultAsync(
            $"public static int M(Span<int> s) {{ Contract.Ensures(Contract.Result<int>() == {expected}); " +
            $"int n = 0; {update} return n; }}");
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static void M(Span<int> s) { s[^2]++; }")]
    [TestCase("[DoesNotThrow] public static void M(Span<int> s) { s[^2] = 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int[] a = { 1, 3 }; Span<int> s = a; s[^2] = 2; return a[0]; }")]
    public async Task ImplicitSpanMutationCannotHideWritesOrFaults(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M(double x) { var y = x * 1; if (y != y) { throw new InvalidOperationException(); } }")]
    [TestCase("[DoesNotThrow] public static void M(double x) { if (x + 0 < x) { throw new InvalidOperationException(); } }")]
    [TestCase(
        "[DoesNotThrow] public static void M(double x) { var y = Twice(x); if (y != x + x) { throw new InvalidOperationException(); } } private static double Twice(double x) { return x * 2; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(Span<int> s) { return s[0]; }")]
    [TestCase("[DoesNotThrow] public static void M(Span<int> s) { s[0] = 1; }")]
    [TestCase("[DoesNotThrow] public static void M(Span<byte> s) { s[^1] = 1; }")]
    [TestCase("[DoesNotThrow] public static void M(Span<byte> s) { s[^1] |= 8; }")]
    [TestCase(
        "public static int M(int[] a, Span<byte> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; s[^1] |= 8; return a[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(Span<int> s) { s[0]++; }")]
    [TestCase(
        "public static int M(int[] a, Span<int> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; s[0] = 2; return a[0]; }"
    )]
    [TestCase(
        "public static int M(int[] a, Span<int> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; s[0] += 2; return a[0]; }"
    )]
    [TestCase(
        "public static int M(Box b, Span<int> s) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); b.Value = 1; s[0] = 2; return b.Value; } public sealed class Box { public int Value; }"
    )]
    [TestCase(
        "public static int M(Box b, Span<int> s, bool c) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); b.Value = 1; s[0] = c ? 2 : 3; return b.Value; } public sealed class Box { public int Value; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new int[1]; Span<int> s = a; s[0] = 1; return a[0]; }"
    )]
    [TestCase(
        "public static int M(ref int alias, Span<int> s) { Contract.Ensures(Contract.Result<int>() == 1); alias = 1; s[0] = 2; return alias; }"
    )]
    [TestCase(
        "public static int M(ref int alias, Span<int> s) { Contract.Ensures(Contract.Result<int>() == 1); alias = 1; Set(s); return alias; } private static void Set(Span<int> s) { s[0] = 2; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(ReadOnlySpan<string> s, bool c) { if (Get(s, c) == null) { throw new InvalidOperationException(); } } private static string Get(ReadOnlySpan<string> s, bool c) { if (c) { return s[0]; } return \"a\"; }"
    )]
    [TestCase("public static void M(Span<int> s) { Contract.Ensures(false); var x = s[0]; }")]
    [TestCase("[EnforcePure] public static void M(Span<double> s, double value) { s[0] = value; }")]
    [TestCase("[EnforcePure] public static void M(Span<double> s) { Set(s); } private static void Set(Span<double> s) { s[0] = 1; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Span<byte> s = stackalloc byte[n]; }")]
    [TestCase("[DoesNotThrow] public static void M() { Span<byte> s = stackalloc byte[4]; s[0] = 1; }")]
    [TestCase(
        "[DoesNotThrow] public static void M() { Span<int> s = stackalloc int[] { 1 }; if (s[0] != 1) { throw new InvalidOperationException(); } }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int x) { Span<int> s = stackalloc int[] { 1 / x }; }")]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; Span<byte> s = stackalloc byte[Grow(a)]; return a[0]; } private static int Grow(int[] a) { a[0] = 2; return 1; }"
    )]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; Span<int> s = stackalloc int[] { a[0] = 2 }; return a[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int n) { Span<byte> s = stackalloc byte[n]; }")]
    [TestCase("[DoesNotThrow] public static void M() { Span<byte> s = stackalloc byte[4]; s[0] = 1; }")]
    [TestCase(
        "[DoesNotThrow] public static void M() { Span<int> s = stackalloc int[] { 1 }; if (s[0] != 1) { throw new InvalidOperationException(); } }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int x) { Span<int> s = stackalloc int[] { 1 / x }; }")]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; Span<byte> s = stackalloc byte[Grow(a)]; return a[0]; } private static int Grow(int[] a) { a[0] = 2; return 1; }"
    )]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; Span<int> s = stackalloc int[] { a[0] = 2 }; return a[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n == -1); Span<char> s = stackalloc char[n++]; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n == int.MaxValue); Span<long> s = stackalloc long[n]; }")]
    [TestCase(
        "public static int M(Span<Outer> s, int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; s[0].Sub.Mutate(); return a[0]; } public struct Inner { public int X; public void Mutate() { X = 1; } } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "public static int M(Span<Outer> s, int[] a) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; s[0].Sub.X = 1; var read = s[0].Sub.X; return a[0]; } public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int n) { Contract.Requires(n == 0); Span<byte> s = stackalloc byte[1 / n]; }")]
    [TestCase("[DoesNotThrow] public static void M<T>(int n) where T : unmanaged { Contract.Requires(n == 2); Span<T> s = stackalloc T[n]; }")]
    [TestCase("public static int M(int n) { Contract.Requires(n >= 0 && n <= 64); Contract.Ensures(Contract.Result<int>() == n); int size = n; Span<byte> s = stackalloc byte[size++]; return size; }")]
    public async Task ClaimsThatDependOnThemAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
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
