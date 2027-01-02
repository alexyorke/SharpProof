using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class RefOutSourceCalleeTests
{
    private const string Types = """
        using SharpProof.Attributes;
        [System.Runtime.CompilerServices.InlineArray(4)]
        public struct InlineFour { private int first; }
        [System.Runtime.CompilerServices.InlineArray(4)]
        public struct StringFour { private string first; }
        [System.Runtime.CompilerServices.InlineArray(4)]
        public struct InlineBuffer<T> { private T first; }
        public sealed class InlineHolder { public InlineFour Data; }
        public static class T
        {
            public static int Counter;
            public static bool TryHalf(int x, out int half)
            {
                if (x % 2 != 0) { half = 0; return false; }
                half = x / 2;
                return true;
            }
            public static void Bump(ref int x) { x = x + 1; }
            public static void Twice(ref int x) { Bump(ref x); Bump(ref x); }
            public static void Swap(ref int a, ref int b) { var t = a; a = b; b = t; }
            public static void Noisy(ref int x) { Counter = 1; x = 1; }
            public static void Keep(ref int x) { }
            public static void Set(out int x) { x = 7; }
            public static void SetAndCount(ref int x) { x = 7; Counter = 1; }
            public static void Keep(ref int value, int unused) { }
        }
        """;

    [TestCase("Step(ref a); return a.Value;", "x + 1", true)]
    [TestCase("Step(ref a); return a.Value;", "x", false)]
    [TestCase("Forward(ref a); return a.Value;", "x + 1", true)]
    [TestCase("Reset(out a); return a.Value;", "2", true)]
    [TestCase("Move(ref a, ref b); return a.Value == x + 1 ? b.Value : -1;", "4", true)]
    [TestCase("Move(ref a, ref a); return a.Value;", "x + 1", false)]
    [TestCase("try { Fail(ref a); } catch { return a.Value; } return x;", "x", false)]
    [TestCase("try { FailInsideReceiver(ref a); } catch { return a.Value; } return x;", "x", false)]
    [TestCase(
        "int observed = x; try { try { FailInsideReceiver(ref a); } finally { observed = a.Value; } } " +
            "catch { return observed; } return x;",
        "x",
        false
    )]
    public async Task PrivateStructOutputsPublishChangedValuesOnReturn(string body, string expected, bool valid)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(expected);
        var result = await ResultAsync(
            "public struct Meter { public int Value; public void Tick() { Value++; } " +
                "public void TickAndThrow() { Value++; throw new System.InvalidOperationException(); } } " +
            "static void Step(ref Meter m) => m.Tick(); " +
            "static void Forward(ref Meter m) => Step(ref m); " +
            "static void Reset(out Meter m) { m.Value = 1; m.Tick(); } " +
            "static void Move(ref Meter first, ref Meter second) { ref Meter alias = ref first; " +
                "alias.Tick(); alias = ref second; alias.Tick(); } " +
            "static void Fail(ref Meter m) { m.Tick(); throw new System.InvalidOperationException(); } " +
            "static void FailInsideReceiver(ref Meter m) => m.TickAndThrow(); " +
            $"public static int M(int x) {{ Contract.Ensures(Contract.Result<int>() == {expected}); " +
                "Meter a = default, b = default; a.Value = x; b.Value = 3; " + body + " }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(valid), result.Reason.ToString());
    }

    [Test]
    public async Task AForwardedCallerReferenceCanAliasItsOwnField()
    {
        var result = await ResultAsync(
            "public struct Meter { public int Value; public int TickAndRead(ref int field) { Value++; return field; } } " +
            "static int Step(ref Meter m, ref int field) => m.TickAndRead(ref field); " +
            "public static int M(ref Meter m, ref int field) { Contract.Requires(m.Value == 0 && field == 0); " +
                "Contract.Ensures(Contract.Result<int>() == 0); return Step(ref m, ref field); }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; T.Bump(ref y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 2); var y = x; T.Twice(ref y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == Contract.Old(x) + 1); T.Bump(ref x); return x; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == (x % 2 == 0 ? x / 2 : -1)); return T.TryHalf(x, out var h) ? h : -1; }"
    )]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>() == (x % 2 == 0)); return T.TryHalf(x, out _); }")]
    [TestCase(
        "public static int M(int x, int y) { Contract.Ensures(Contract.Result<int>() == y - x); var a = x; var b = y; T.Swap(ref a, ref b); return a - b; }"
    )]
    [TestCase("[EnforcePure] public static int M(int x) { var y = x; T.Bump(ref y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var y = x; T.Keep(ref y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); T.Set(out var y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var y = 1; T.Keep(ref y, y = x); return y; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 7); var y = 0; T.SetAndCount(ref y); return y; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; try { T.Bump(ref y); } catch (System.Exception) { } return y; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref InlineFour buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i]; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(InlineHolder owner, int i) { Contract.Requires(owner != null && i >= 0 && i < 4); return owner.Data[i]; }"
    )]
    [TestCase("private static InlineFour data; [DoesNotThrow] public static int M() => data[0];")]
    [TestCase(
        "[DoesNotThrow] public static string M(ref StringFour buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i]; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ref StringFour buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i]?.Length ?? 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static T M<T>(ref InlineBuffer<T> buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i]; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int? M(ref InlineBuffer<int?> buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i]; }"
    )]
    public async Task ReferenceArgumentsAreModeled(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var y = x; T.Bump(ref y); return y; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x / 2); return T.TryHalf(x, out var h) ? h : -1; }")]
    [TestCase("[EnforcePure] public static int M(int x) { var y = x; T.Noisy(ref y); return y; }")]
    [TestCase("[EnforcePure] public static void M(out int n) { try { T.Set(out n); } catch { n = 0; } }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); T.Bump(ref x); return x; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(InlineHolder owner, int i) { Contract.Requires(owner != null && i == 4); return owner.Data[i]; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(InlineHolder owner) { Contract.Requires(owner == null); return owner.Data[0]; }")]
    [TestCase("[EnforcePure] public static void M(InlineHolder owner) { Contract.Requires(owner != null); owner.Data[0] = 7; }")]
    [TestCase("private static InlineFour data; [EnforcePure] public static int M() => data[0];")]
    [TestCase(
        "[DoesNotThrow] public static int M(ref StringFour buffer, int i) { Contract.Requires(i >= 0 && i < 4); return buffer[i].Length; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(ref StringFour buffer, int i) { Contract.Requires(i == 4); return buffer[i]; }"
    )]
    [TestCase("private static StringFour strings; [EnforcePure] public static string M() => strings[0];")]
    [TestCase(
        "[DoesNotThrow] public static T M<T>(ref InlineBuffer<T> buffer, int i) { Contract.Requires(i < 0); return buffer[i]; }"
    )]
    public async Task WrongClaimsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(
        "public static int F; public static int M() { Contract.Ensures(Contract.Result<int>() == 1); F = 0; T.Bump(ref F); return F; }"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var y = x; T.Swap(ref y, ref y); return y; }")]
    public async Task ReferenceArgumentsWithoutReliableWritebackStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("private static readonly int F = 7; [EnforcePure] public static ref readonly int M() => ref F;")]
    [TestCase("private static int F; [EnforcePure] public static ref int M() => ref F;")]
    [TestCase("private static int F; [ZeroAllocations] public static ref readonly int M() { return ref F; }")]
    [TestCase("private static int F; [ZeroAllocations] public static ref int M() { F++; return ref F; }")]
    [TestCase("private int F; [DoesNotThrow] public ref readonly int M() => ref this.F;")]
    [TestCase(
        "public readonly struct Shape { public readonly int N; } private readonly Shape F; [ZeroAllocations] public ref readonly Shape M() => ref F;"
    )]
    [TestCase("public struct S { private static int F; [ZeroAllocations] public static ref readonly int M() => ref F; }")]
    [TestCase("private static int F; [EnforcePure] public static ref readonly int M(int x) { Contract.Requires(x > 0); return ref F; }")]
    [TestCase("[EnforcePure] public static ref readonly int M(in int x) => ref x;")]
    [TestCase("[EnforcePure] public static ref int M(bool c, ref int a, ref int b) => ref (c ? ref a : ref b);")]
    [TestCase("[DoesNotThrow] public static ref int M(int[] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); return ref a[i]; }")]
    [TestCase("[DoesNotThrow] public static ref readonly object M(object[] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); return ref a[i]; }")]
    [TestCase("public sealed class Box { public int F; } [DoesNotThrow] public static ref int M(Box b) { Contract.Requires(b != null); return ref b.F; }")]
    [TestCase("[ZeroAllocations] public static ref int M() => ref System.Runtime.CompilerServices.Unsafe.NullRef<int>();")]
    [TestCase("[EnforcePure] public static ref dynamic M(ref dynamic x) => ref x;")]
    [TestCase("[EnforcePure] public static ref int[][] M(ref int[][] x) => ref x;")]
    [TestCase("[EnforcePure] public static ref dynamic M(ref dynamic x) => ref Helper(ref x); static ref dynamic Helper(ref dynamic x) => ref x;")]
    [TestCase("[EnforcePure] public static ref int[][] M(ref int[][] x, ref int[][] y) { ref int[][] r = ref x; r = ref y; return ref r; }")]
    [TestCase("[DoesNotThrow] public static ref readonly dynamic M(dynamic[] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); return ref a[i]; }")]
    [TestCase("[DoesNotThrow] public static ref int[][] M(int[][][] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); return ref a[i]; }")]
    [TestCase(
        "[DoesNotThrow] public static ref int[][] M(int[][][] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); " +
        "ref int[][] rows = ref Pick(a, i); return ref rows; } static ref int[][] Pick(int[][][] a, int i) => ref a[i];"
    )]
    [TestCase(
        "static int[][] data; static ref readonly int[][] Rows => ref data; " +
        "[EnforcePure] public static ref readonly int[][] M() { ref readonly int[][] rows = ref Rows; return ref rows; }"
    )]
    public async Task FieldAddressEffectsAreVerifiedWithoutAPointeeValue(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; public sealed class C { " + member + " }");
        var target = project.Snapshot.Callables.Single();

        Assert.That(target.Total, Is.Not.Null);
        Assert.That(target.Total!.Result, Is.Null);

        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var result = response.ClaimResults.Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("private static int F; [EnforcePure] public static ref readonly int M() { F++; return ref F; }")]
    [TestCase(
        "private static int F; [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] [EnforcePure] public static ref readonly int M() => ref F;"
    )]
    [TestCase("[DoesNotThrow] public static ref int M(int[] a, int i) => ref a[i];")]
    [TestCase("[DoesNotThrow] public static ref int[][] M(int[][][] a, int i) => ref a[i];")]
    [TestCase(
        "[DoesNotThrow] public static ref int[][] M(int[][][] a, int i) { ref int[][] rows = ref Pick(a, i); return ref rows; } " +
        "static ref int[][] Pick(int[][][] a, int i) => ref a[i];"
    )]
    [TestCase(
        "static int[][] data; static ref readonly int[][] Rows { get { data = null; return ref data; } } " +
        "[EnforcePure] public static ref readonly int[][] M() { ref readonly int[][] rows = ref Rows; return ref rows; }"
    )]
    [TestCase("[EnforcePure] public static ref dynamic M(ref dynamic x) { x = null; return ref x; }")]
    [TestCase("[EnforcePure] public static ref dynamic M(ref dynamic x) => ref Helper(ref x); static ref dynamic Helper(ref dynamic x) { x = null; return ref x; }")]
    [TestCase("[EnforcePure] public static ref int[][] M(ref int[][] x, int[][] other) { x = other; return ref x; }")]
    [TestCase("public sealed class Box { public int F; } [DoesNotThrow] public static ref int M(Box b) => ref b.F;")]
    [TestCase("public sealed class Box { public int F; } [DoesNotThrow] public static ref int M(bool c, Box x, Box y) => ref (c ? x : y).F;")]
    public async Task ReferenceReturnEffectViolationsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task MutableCovariantArrayReferenceReturnDoesNotProveDoesNotThrow()
    {
        var result = await ResultAsync(
            "[DoesNotThrow] public static ref object M(object[] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); return ref a[i]; }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("private static int F; public static ref readonly int M() { Contract.Ensures(Contract.Result<int>() == 0); return ref F; }")]
    [TestCase("public static ref int[][] M(ref int[][] x) { Contract.Ensures(Contract.Result<int[][]>() == null); return ref x; }")]
    [TestCase("private static int F; static C() { F++; } [EnforcePure] public static ref readonly int M() => ref F;")]
    [TestCase(
        "private static int F; static C() { throw new System.InvalidOperationException(); } [DoesNotThrow] public static ref readonly int M() => ref F;"
    )]
    [TestCase(
        "private static readonly object Gate = new object(); private static int F; [ZeroAllocations] public static ref readonly int M() => ref F;"
    )]
    public async Task ReturningAReferenceDoesNotEstablishAValueContract(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task AStructFieldAddressKeepsItsTypeInitializer()
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public struct S { private static int F; "
                + "static S() { throw new System.InvalidOperationException(); } [DoesNotThrow] public static ref readonly int M() => ref F; }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var result = response.ClaimResults.Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("ref readonly int alias = ref Read(); F = 2; return alias == 1;")]
    [TestCase("int copy = Read(); return copy == 1;")]
    public async Task APreconditionDoesNotMakeTheAddressAValue(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(
            "private static int F; [ZeroAllocations] static ref readonly int Read() => ref F; "
                + "public static bool M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<bool>()); F = x; "
                + body
                + " }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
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
