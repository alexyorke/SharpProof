using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InitializedStaticReadTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public static class Cache
        {
            public static readonly System.Collections.Generic.List<int> Items = new System.Collections.Generic.List<int>();
            public static int Hits = 5;
        }
        public static class Loud
        {
            public static int Count;
            static Loud() { System.Console.WriteLine(); }
        }
        public static class LoudFieldsOnly
        {
            public static int Count = Create();
            public static int Other = Create();
            public static int Pick(bool first) => first ? Count : Other;
            private static int Create() { System.Console.WriteLine(); return 1; }
        }
        public sealed class Box { public int Value; }
        public static class Deferred
        {
            public static int P { get; } = Create();
            public static int Q { get; } = Create() + 1;
            public static int Touch(int n) { return n; }
            private static int Create() { System.Console.WriteLine(); return 5; }
        }
        public static class ThreadSlots
        {
            [System.ThreadStatic] public static readonly int Value = 1;
        }
        public static class Keys
        {
            public static readonly System.Type Key = typeof(Keys);
            public static readonly System.Buffers.SearchValues<char> Markup = System.Buffers.SearchValues.Create("<>&");
            public static int Hits = 3;
        }
        public static class Sizes
        {
            public static readonly double Scale = 3 / 1024.0;
            public static readonly long Bits = (long)System.Math.Ceiling(Scale * 8);
        }
        public static class H
        {
            public static int Tag(object o, int x) { return x + 1; }
        }
        """;

    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Hits >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return H.Tag(Cache.Items, x); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Keys.Hits >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return H.Tag(Keys.Key, x); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Sizes.Bits >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Loud.Count >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return LoudFieldsOnly.Count >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return ThreadSlots.Value == 1 ? x : x; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 && n > 0 ? Deferred.P : 0; return 1; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 && n > 0 ? 0 : Deferred.P; return 1; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 ? (n > 0 ? Deferred.P : 0) : 0; return 1; }"
    )]
    public async Task AdmittedInitializerStaticsAreRead(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); return Cache.Hits; }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() != null); return Cache.Items; }")]
    [TestCase("[EnforcePure] public static int M() { return Cache.Hits; }")]
    [TestCase("[EnforcePure] public static object M() { return Cache.Items; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Cache.Hits; }")]
    [TestCase("[DoesNotThrow] public static int M() { return Loud.Count; }")]
    [TestCase("[EnforcePure] public static int M() { return Loud.Count; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Loud.Count; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; int ignored = Loud.Count; return before == b.Value ? 1 : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M() => LoudFieldsOnly.Count;")]
    [TestCase("[EnforcePure] public static int M() => LoudFieldsOnly.Count;")]
    [TestCase("[DoesNotThrow] public static int M(bool first) => LoudFieldsOnly.Pick(first);")]
    [TestCase("[EnforcePure] public static int M(bool first) => LoudFieldsOnly.Pick(first);")]
    [TestCase("[ZeroAllocations] public static int M(bool first) => LoudFieldsOnly.Pick(first);")]
    [TestCase("[ZeroAllocations] public static int M() => LoudFieldsOnly.Count;")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return LoudFieldsOnly.Count; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return ThreadSlots.Value; }")]
    [TestCase("[EnforcePure] public static int M() => ThreadSlots.Value;")]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 && n > 0 ? Deferred.P : Deferred.Q; return 1; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; var x = v > 0 && n > 0 ? Deferred.P : 0; _ = Deferred.P; return x == x ? 1 : 1; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 && n > 0 ? Deferred.P : Deferred.Touch(v); return 1; }"
    )]
    [TestCase(
        "public static int M(Box b, int n) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); var v = b.Value; _ = v > 0 && Deferred.Touch(v) > 0 ? Deferred.P : 0; return 1; }"
    )]
    public async Task TheReadStaysConservative(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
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
