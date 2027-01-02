using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class RuntimeTypeTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public readonly struct Span
        {
            private readonly long ticks;
            public Span(long ticks) { this.ticks = ticks; }
            public long Ticks => ticks;
            public override bool Equals(object? obj) => obj is Span other && other.ticks == ticks;
            public override int GetHashCode() => 0;
        }
        """;

    private const string Read = "static T Read<T>(object value) => (T)value; ";

    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return Read<int>(x); } " + Read, true
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return Read<int?>(x) ?? 0; } " + Read, true
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == -1); return Read<int?>(null) ?? -1; } " + Read, true
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() != x); return Read<int>(x); } " + Read, false
    )]
    [TestCase("[DoesNotThrow] public static int M() => Read<int>(null); " + Read, false)]
    [TestCase("[DoesNotThrow] public static long M(int x) => Read<long>(x); " + Read, false)]
    [TestCase("[DoesNotThrow] public static long M(int x) => Read<long?>(x) ?? -1; " + Read, false)]
    public async Task BoundUnboxingPreservesPayloadAndFaultObligations(string member, bool proven)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is int; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(!Contract.Result<bool>()); object o = x; return o is long; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is int?; }")]
    [TestCase(
        "public static bool M(int x) { Contract.Ensures(!Contract.Result<bool>()); object o = (System.DayOfWeek)x; return o is int?; }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object o = null; return o is int?; }")]
    [TestCase(
        "public static bool M(string text) { Contract.Ensures(Contract.Result<bool>()); System.IComparable view = text; return object.ReferenceEquals(view, text); }"
    )]
    [TestCase(
        "public static bool M(string text) { Contract.Requires(text != null); Contract.Ensures(!Contract.Result<bool>()); System.IComparable view = text; text = null; return object.ReferenceEquals(view, text); }"
    )]
    [TestCase(
        "public static bool M(string text) { Contract.Ensures(Contract.Result<bool>() == (text == null)); System.Collections.Generic.IEnumerable<char> view = text; return view == null; }"
    )]
    [TestCase("[EnforcePure] public static bool M(object o) { return o is System.Nullable<System.DateTime>; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); object o = x; return (int)o; }")]
    [TestCase("public static int M(System.DayOfWeek d) { Contract.Ensures(Contract.Result<int>() == (int)d); object o = d; return (int)o; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; try { _ = (uint)o; return false; } catch (System.InvalidCastException) { return true; } }")]
    [TestCase("public static bool M(char c) { Contract.Ensures(Contract.Result<bool>()); object o = c; try { _ = (ushort)o; return false; } catch (System.InvalidCastException) { return true; } }")]
    [TestCase("public static bool M(byte b) { Contract.Ensures(Contract.Result<bool>()); object o = b; try { _ = (bool)o; return false; } catch (System.InvalidCastException) { return true; } }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); object o = x; return o is int i ? i : 0; }")]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); object e = new System.ArgumentException(\"m\"); return e is System.Exception; }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object e = new System.Exception(\"m\"); return e is System.ArgumentException; }"
    )]
    [TestCase("public static bool M(long x) { Contract.Ensures(Contract.Result<bool>()); return new Span(x).Equals(new Span(x)); }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { object o = x; return (int)o; }")]
    [TestCase("[EnforcePure] public static int M(int x) { return (int)(object)x; }")]
    [TestCase("[EnforcePure] public static bool M(object o) { return o is int i && i > 0; }")]
    [TestCase("[EnforcePure] public static bool M(Span s, object o) { return s.Equals(o); }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is string s ? s.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is object[] a ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { if (!(o is int[] a)) { return 0; } return a.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][] a ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { if (!(o is string[][] a)) { return 0; } return a.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][][] a ? a.Length : 0; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(object o) { if (o is int[][] rows && rows.Length > 0) { var row = rows[0]; if (row != null && row.Length > 0) return row[0]; } return 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][] ? ((int[][])o).Length : 0; }")]
    [TestCase("[DoesNotThrow] public static bool M(object o) { return (o as int[][]) is null; }")]
    [TestCase(
        "public static int Positive(int x) { Contract.Requires(x >= 0); return x; } [DoesNotThrow] public static int M(object o) { return o is string s ? Positive(s.Length) : Positive(1); }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); System.Array x = new int[3]; return x is System.Collections.Generic.IEnumerable<int>; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); System.Array x = new string[3]; return x is System.Collections.Generic.IList<string>; }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object x = new int[3]; return x is uint[]; }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); System.Array x = new int[3]; return x is System.Collections.Generic.IList<string>; }")]
    public async Task RuntimeTypeClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("var rows = value as int[][]; return rows == null ? 0 : rows.Length;", true)]
    [TestCase("var rows = value as int[][]; return rows.Length;", false)]
    [TestCase("if (!(value is int[][])) return 0; var rows = (int[][])value; return rows.Length;", true)]
    [TestCase("var rows = (int[][])value; return rows == null ? 0 : rows.Length;", false)]
    [TestCase("var groups = value as string[][][]; return groups == null ? 0 : groups.Length;", true)]
    [TestCase("var groups = value as string[][][]; return groups == null ? 0 : groups[0].Length;", false)]
    public async Task AReferenceCastRetainsArrayNullness(string body, bool proven)
    {
        var source = Types + "\npublic static class C { [DoesNotThrow] public static int M(object value) { " + body + " } }";
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase(
        "public static bool M(string text) { Contract.Requires(text != null); Contract.Ensures(Contract.Result<bool>()); System.IConvertible view = (System.IConvertible)text; return object.ReferenceEquals(view, null); }"
    )]
    [TestCase(
        "public static bool M(string text) { Contract.Requires(text != null); Contract.Ensures(Contract.Result<bool>()); System.IComparable view = text; text = null; return object.ReferenceEquals(view, text); }"
    )]
    [TestCase("[DoesNotThrow] public static long M(int x) { object o = x; return (long)o; }")]
    [TestCase("[DoesNotThrow] public static uint M(int x) { object o = x; return (uint)o; }")]
    [TestCase("[DoesNotThrow] public static ushort M(char c) { object o = c; return (ushort)o; }")]
    [TestCase("[DoesNotThrow] public static bool M(byte b) { object o = b; return (bool)o; }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { object o = x; return o is int k ? 10 / k : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return ((int[][])o).Length; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is long; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is long?; }")]
    [TestCase(
        "[DoesNotThrow] public static int M() { object e = new System.Exception(\"m\"); return ((System.ArgumentException)e).HResult; }"
    )]
    public async Task WrongRuntimeTypeClaimsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M(object o) { Contract.Ensures(!Contract.Result<bool>()); return o is int; }")]
    [TestCase("public static bool M(object o) { Contract.Ensures(!Contract.Result<bool>()); return o is int?; }")]
    [TestCase("public static bool M(object o) { Contract.Ensures(Contract.Result<bool>()); return o == null || o is int; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return (int)o; }")]
    public async Task UnknownObjectsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[,][] a ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { return o is int[][] a ? a[0][0] : 0; }")]
    public async Task UnsupportedOrUnguardedJaggedArrayCastsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [Test]
    public async Task BoxingIsAnAllocation()
    {
        Assert.That(
            (await ResultAsync("[ZeroAllocations] public static bool M(int x) { object o = x; return o is int; }")).Outcome,
            Is.Not.EqualTo(WorkerClaimOutcome.Proven)
        );
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason
                + " "
                + string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
                + " | "
                + string.Join(
                    "; ",
                    response.ClaimResults.Select(result =>
                        response.Manifest.Claims.Single(claim => claim.ClaimId == result.ClaimId).Kind
                        + "/"
                        + result.Outcome
                        + "/"
                        + result.Reason
                    )
                )
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
