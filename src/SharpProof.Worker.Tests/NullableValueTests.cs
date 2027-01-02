using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class NullableValueTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public readonly struct Span
        {
            private readonly long ticks;
            public Span(long ticks) { this.ticks = ticks; }
            public long Ticks => ticks;
        }
        public readonly struct Header
        {
            public static implicit operator string(Header value) => throw new System.InvalidOperationException();
        }
        public readonly struct Tagged
        {
            private readonly int tag;
            public Tagged(int tag) { this.tag = tag; }
            public int Tag => tag;
            public static implicit operator Tagged?(string? text) => new Tagged(5);
        }
        """;

    private const string GenericBox = "static object Box<T>(T n) => n; ";

    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == n.HasValue); return Box(n) != null; } "
            + GenericBox, true
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int? n = x; return (int)Box(n); } "
            + GenericBox, true
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); "
            + "int? n = x; System.IComparable value = n; return (int)value; }", true
    )]
    [TestCase("[DoesNotThrow] public static int M(int? n) => (int)Box(n); " + GenericBox, false)]
    [TestCase("[ZeroAllocations] public static object M(int? n) { Contract.Requires(n.HasValue); return Box(n); } " + GenericBox, false)]
    public async Task BoundNullableBoxingPreservesPayloadAndAllocation(string member, bool proven)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int? n = x; return n.Value; }")]
    [TestCase("[DoesNotThrow] public static string M() { Header? h = null; return h; }")]
    [TestCase(
        "public static bool M(Header? h) { Contract.Requires(!h.HasValue); Contract.Ensures(Contract.Result<bool>()); string text = h; return text == null; }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = Read(i++); return i == 1; } static Header? Read(int n) => null;"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new int?(x).Value; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return !new int?().HasValue; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int? n = new int?(x++); return n.Value + 1; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int? n = new(); return n.HasValue; }")]
    [TestCase("[EnforcePure] public static bool M(int x) { return new int?(x).HasValue; }")]
    [TestCase("[DoesNotThrow] public static bool M(System.Guid x) { var value = new System.Guid?(x); return true; }")]
    [TestCase("[DoesNotThrow] public static bool M() { var value = new System.Guid?(); return true; }")]
    [TestCase("public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == n.HasValue); return n != null; }")]
    [TestCase("public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? n.Value : 3)); return n ?? 3; }")]
    [TestCase(
        "public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == n.GetValueOrDefault()); return n is int v ? v : 0; }"
    )]
    [TestCase(
        "public static int? M(int? a, int? b) { Contract.Ensures(Contract.Result<int?>().HasValue == (a.HasValue && b.HasValue)); return a + b; }"
    )]
    [TestCase("public static int? M(int? a, int? b) { Contract.Ensures(Contract.Result<int?>() == a + b); return a + b; }")]
    [TestCase(
        "public static bool M(int? a, int b) { Contract.Ensures(Contract.Result<bool>() == (a.HasValue && a.Value < b)); return a < b; }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int? a = null; int? b = null; return a == b; }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); int? a = null; int? b = null; return a <= b; }")]
    [TestCase(
        "public static long M(Span? s) { Contract.Ensures(Contract.Result<long>() == (s.HasValue ? s.Value.Ticks : -1)); return s.HasValue ? s.Value.Ticks : -1; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); Span? s = new Span(x); return s.Value.Ticks; }"
    )]
    [TestCase("public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == n.GetValueOrDefault(4)); return n ?? 4; }")]
    [TestCase(
        "public static int M(int? n) { Contract.Ensures(!n.HasValue || Contract.Result<int>() == (int)n); return n.GetValueOrDefault(); }"
    )]
    [TestCase("public static long? M(int? n) { Contract.Ensures(Contract.Result<long?>() == n); return n; }")]
    [TestCase(
        "public static int M(System.DayOfWeek? day) { Contract.Requires(day.HasValue); Contract.Ensures(Contract.Result<int>() == unchecked((int)day)); return (int)day.Value; }"
    )]
    [TestCase(
        "public static bool M(System.DayOfWeek? day) { Contract.Ensures(Contract.Result<bool>() == unchecked((int?)day).HasValue); return day.HasValue; }"
    )]
    [TestCase(
        "public static int M(int? n) { Contract.Requires(n.HasValue && n.Value >= 0 && n.Value <= 255); Contract.Ensures(Contract.Result<int>() == checked((int)(Port?)n)); return n.Value; } public enum Port : byte { First = 1 }"
    )]
    [TestCase("[EnforcePure] public static int M(int? n) { return n ?? 0; }")]
    [TestCase("[EnforcePure] public static int M(int x) { int? n = x; return n.Value; }")]
    [TestCase("[EnforcePure] public static int M(int? n) { return n.HasValue ? n.Value : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(int? n) { return n.GetValueOrDefault(); }")]
    [TestCase("[ZeroAllocations] public static int M(int? n) { return n ?? 0; }")]
    [TestCase("public static bool M(bool? a) { Contract.Ensures(Contract.Result<bool>()); return (a & false) == false; }")]
    [TestCase("public static bool M(bool? a) { Contract.Ensures(Contract.Result<bool>()); return (a | true) == true; }")]
    [TestCase(
        "public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? n.Value : -1)); n++; return n ?? -1; }"
    )]
    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == (n.HasValue && n.Value == 3)); return n.Equals(3); }"
    )]
    [TestCase(
        "public static bool M(int? value, long other) { Contract.Ensures(!Contract.Result<bool>()); return value.Equals(other); }"
    )]
    [TestCase(
        "public static bool M(int? value, long? other) { Contract.Ensures(Contract.Result<bool>() == (!value.HasValue && !other.HasValue)); return value.Equals(other); }"
    )]
    [TestCase(
        "public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? n.Value : 0)); return n.GetHashCode(); }"
    )]
    [TestCase(
        "public static int M(long? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : -1)); return ((int?)n) ?? -1; }"
    )]
    [TestCase(
        "public static int M(byte? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : 0)); return n.GetHashCode(); }"
    )]
    [TestCase(
        "public static int M(char? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : 0)); return n.GetHashCode(); }"
    )]
    [TestCase(
        "public static int M(short? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : 0)); return n.GetHashCode(); }"
    )]
    [TestCase(
        "public static int M(ushort? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : 0)); return n.GetHashCode(); }"
    )]
    [TestCase(
        "public static System.DayOfWeek? M(System.DayOfWeek? d) { Contract.Requires(d.HasValue); Contract.Ensures((int)Contract.Result<System.DayOfWeek?>().Value == ~(int)d.Value); return ~d; }"
    )]
    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == n.HasValue); return n is int; }"
    )]
    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == n.HasValue); return n is int?; }"
    )]
    [TestCase(
        "public static bool M(double? v) { Contract.Ensures(Contract.Result<bool>() == v.HasValue); return v.HasValue; }"
    )]
    [TestCase(
        "public static bool M(System.DateTime? v) { Contract.Ensures(Contract.Result<bool>() == v.HasValue); return v.HasValue; }"
    )]
    public async Task NullableClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == 0); return n ?? 0; }")]
    [TestCase("public static bool M(int? a, int? b) { Contract.Ensures(Contract.Result<bool>()); return a == b; }")]
    [TestCase("public static int? M(int? a, int? b) { Contract.Ensures(Contract.Result<int?>().HasValue); return a + b; }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { int? n = x; return n is 3 ? 10 / (x - x) : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { return new int?(1 / x).Value; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return new int?().HasValue; }")]
    [TestCase(
        "public static int M(System.DayOfWeek? day) { Contract.Requires(day.HasValue); Contract.Ensures(Contract.Result<int>() == unchecked((int)day)); return unchecked((int)day.Value + 1); }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(int? n) => checked((Port?)n).HasValue; public enum Port : byte { First = 1 }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int? n = 17; return Box(n) == null; } " + GenericBox)]
    public async Task WrongNullableClaimsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>()); return n is int?; }")]
    [TestCase("public static int M(long? n) { Contract.Ensures(Contract.Result<int>() == (n.HasValue ? (int)n.Value : 0)); return n.GetHashCode(); }")]
    [TestCase("public static System.DayOfWeek? M(System.DayOfWeek? d) { Contract.Ensures(Contract.Result<System.DayOfWeek?>() == d); return ~d; }")]
    [TestCase("public static bool M(double? v) { Contract.Ensures(!Contract.Result<bool>()); return v.HasValue; }")]
    [TestCase("[EnforcePure] public static int M(int? n) { return n.Value; }")]
    [TestCase("[EnforcePure] public static int M(int? n) { return (int)n; }")]
    [TestCase("[DoesNotThrow] public static int M(int? n) { return n.Value; }")]
    [TestCase("[DoesNotThrow] public static int M(System.DayOfWeek? day) => unchecked((int)day);")]
    [TestCase("[DoesNotThrow] public static string M(Header? h) => h;")]
    [TestCase("[EnforcePure] public static string M(Header? h) => h;")]
    [TestCase("[DoesNotThrow] public static nint M(nint? n) { return n.Value; }")]
    [TestCase("[EnforcePure] public static nuint M(nuint? n) { return n.Value; }")]
    [TestCase("[ZeroAllocations] public static bool M(int? n) { return n.Equals(3); }")]
    [TestCase("[ZeroAllocations] public static bool M(int? value, long other) => value.Equals(other);")]
    [TestCase(
        "public static bool M(int? value, long? other) { Contract.Ensures(!Contract.Result<bool>()); return value.Equals(other); }"
    )]
    [TestCase(
        "public static bool M(int? value, long other) { Contract.Requires(value.HasValue && value.Value == 1 && other == 1); Contract.Ensures(Contract.Result<bool>()); return value.Equals(other); }"
    )]
    [TestCase("[EnforcePure] public static string M(int? n) { return n.ToString(); }")]
    [TestCase("[EnforcePure] public static string M(System.DayOfWeek? n) { return n.ToString(); }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); Tagged? t = (string?)null; return t.HasValue; }")]
    public async Task AnEmptyValueReadIsNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[ZeroAllocations] public static int M(int x) { int? n = x; return n.Value; }")]
    [TestCase("[EffectContract(SharpProofEffect.None)] public static int M(int x) { int? n = x; return n.Value; }")]
    public async Task MakingAValueIsNotAnAllocation(string member)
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
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
