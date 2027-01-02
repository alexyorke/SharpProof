using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class GenericValueSpecializationCallTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    private const string Helpers = """
        public readonly struct P
        {
            public readonly int V;
            public P(int v) { V = v; }
        }
        public interface IBump { void Bump(); }
        public struct Q : IBump
        {
            public int V;
            public void Bump() { V++; }
        }
        public sealed class Holder<T>
        {
            public static T Echo(T x) { return x; }
        }
        public static class H
        {
            public static T Id<T>(T x) { return x; }
            public static T Relay<T>(T x) { T Read(T y) => y; return Read(x); }
            public static T? Optional<T>(T? x) where T : struct => x;
            public static T? Forward<T>(T? x) where T : struct => Optional(x);
            public static int Read<T>((T, int) pair) => pair.Item2;
            public static bool Ready<T>(System.Threading.Tasks.ValueTask<T> t) => t.IsCompleted;
            public static T Def<T>() { return default(T); }
            public static T Require<T>(T value, string name) where T : class
            {
                if (value is null) throw new ArgumentNullException(name);
                return value;
            }
            public static object Box<T>(T x) { return x; }
            public static object BoxDef<T>() { return (object)default(T); }
            public static bool Eq<T>(T a, T b) { return System.Collections.Generic.EqualityComparer<T>.Default.Equals(a, b); }
            public static T Pick<T>(bool b, T x, T y) { return b ? x : y; }
            public static T Fail<T>(T x) { throw new InvalidOperationException(); }
            public static bool IsNull<T>(T x) { return x is null; }
            public static bool NullIn<T>(System.Collections.Generic.List<T> xs, T x) { return x is null; }
            public static bool Same<T>(T a, T b) where T : class { return a == b; }
            public static T Bumped<T>(T x) where T : IBump { x.Bump(); return x; }
        }
        """;

    private const string Make = "static T Make<T>() where T : new() => new T(); ";

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Make<int>(); } " + Make, true)]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); return Make<bool>(); } " + Make, true)]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Make<P>().V; } " + Make, true)]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() != 0); return Make<int>(); } " + Make, false)]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Make<Counter>().Count; } "
            + "public struct Counter { public int Count; public Counter() { Count = 4; } } " + Make, false
    )]
    [TestCase(
        "[DoesNotThrow] public static int M() => Make<Counter>().Count; "
            + "public struct Counter { public int Count; public Counter() { throw new InvalidOperationException(); } } " + Make, false
    )]
    public async Task GenericParameterlessConstructionPreservesConstructorEffects(string member, bool proven)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("public static string M(string s) { Contract.Ensures(Contract.Result<string>() == s); return H.Id(s); }")]
    [TestCase("public static object M(object o) { Contract.Ensures(Contract.Result<object>() == o); return H.Id(o); }")]
    [TestCase("public static int[] M(int[] a) { Contract.Ensures(Contract.Result<int[]>() == a); return H.Id(a); }")]
    [TestCase("public static int? M(int? v) { Contract.Ensures(Contract.Result<int?>() == v); return H.Id(v); }")]
    [TestCase("public static int? M(int? v) { Contract.Ensures(Contract.Result<int?>() == v); return H.Relay(v); }")]
    [TestCase("public static int? M(int? v) { Contract.Ensures(Contract.Result<int?>() == v); return H.Optional(v); }")]
    [TestCase("public static bool M(int? v) { Contract.Ensures(Contract.Result<bool>() == v.HasValue); return H.Forward(v).HasValue; }")]
    [TestCase("[DoesNotThrow] public static int M((string, int) pair) => H.Read(pair);")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return H.Def<int?>() == null; }")]
    [TestCase("public static bool M(int? v) { Contract.Ensures(Contract.Result<bool>() == !v.HasValue); return H.IsNull(v); }")]
    [TestCase("public static bool M(int? a, int? b) { Contract.Ensures(Contract.Result<bool>() == b.HasValue); return H.Pick(false, a, b).HasValue; }")]
    [TestCase("public static int M(int v) { Contract.Ensures(Contract.Result<int>() == v); return H.Id(new P(v)).V; }")]
    [TestCase("[DoesNotThrow] public static DateTime M(DateTime d) { return H.Id(d); }")]
    [TestCase(
        "public static string M(string a, string b) { Contract.Ensures(Contract.Result<string>() == b); return H.Pick(false, a, b); }"
    )]
    [TestCase("public static string M(string s) { Contract.Ensures(Contract.Result<string>() == s); return Holder<string>.Echo(s); }")]
    [TestCase("public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s == null)); return H.IsNull(s); }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); return H.IsNull(default(P)); }")]
    [TestCase("public static bool M(DateTime d) { Contract.Ensures(!Contract.Result<bool>()); return H.IsNull(d); }")]
    [TestCase("public static string M() { Contract.Ensures(Contract.Result<string>() == null); return H.Def<string>(); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return H.Def<P>().V; }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() != null); return H.BoxDef<P>(); }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() != null); return H.BoxDef<int>(); }")]
    [TestCase("public static object M(P p) { Contract.Ensures(Contract.Result<object>() != null); return H.Box(p); }")]
    [TestCase("public static bool M(P p) { Contract.Ensures(!Contract.Result<bool>()); return H.Box(p) == H.Box(p); }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() == null); return H.BoxDef<string>(); }")]
    public async Task SpecializedCalleesAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static string M(string s) { return H.Fail(s); }")]
    [TestCase("[EnforcePure] public static void M(Holder<int> item) { H.Require(item, nameof(item)); }")]
    [TestCase("[EnforcePure] public static void M(IDisposable item) { H.Require(item, nameof(item)); }")]
    [TestCase("[EnforcePure] public static void M(Func<int, bool> filter) { H.Require(filter, nameof(filter)); }")]
    [TestCase(
        "public static string M(string a, string b) { Contract.Ensures(Contract.Result<string>() == a); return H.Pick(false, a, b); }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return H.IsNull(default(P)); }")]
    [TestCase("[DoesNotThrow] public static P M(P p) { return H.Fail(p); }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() == null); return H.BoxDef<P>(); }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() == null); return H.BoxDef<int>(); }")]
    public async Task SpecializedCalleesAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M(string a, string b) { Contract.Ensures(Contract.Result<bool>() == (a == b)); return H.Same(a, b); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return H.Bumped(new Q()).V; }")]
    [TestCase("public static int? M(int? v) { Contract.Ensures(Contract.Result<int?>().HasValue); return H.Id(v); }")]
    [TestCase("public static int? M(int? v) { Contract.Ensures(Contract.Result<int?>().HasValue); return H.Optional(v); }")]
    [TestCase("public static int M((string, int) pair) { Contract.Ensures(Contract.Result<int>() == 0); return H.Read(pair); }")]
    [TestCase("[DoesNotThrow] public static bool M(System.Threading.Tasks.ValueTask<int> t) => H.Ready(t);")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return H.Def<int?>().HasValue; }")]
    [TestCase(
        "public static bool M(System.Collections.Generic.List<int?> xs) { Contract.Ensures(!Contract.Result<bool>()); return H.NullIn(xs, null); }"
    )]
    public async Task UnsupportedSpecializationsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return H.Eq(new P(1), new P(1)); }")]
    [TestCase("public static bool M(string a) { Contract.Ensures(Contract.Result<bool>()); return H.Eq(a, a); }")]
    public async Task OpaqueEqualityIsNotRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + Helpers + "\npublic static class C { " + member + " }\n");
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
