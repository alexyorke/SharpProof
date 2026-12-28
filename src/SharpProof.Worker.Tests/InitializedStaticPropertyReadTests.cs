using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A static auto-property, or a static getter that only returns a static
// field, of a type whose initializer only fills in its own statics with
// fresh values. The getter runs that initializer, which no body can observe,
// then reads the field as in a type with no initializer: an unknown value and
// a read of static state. An effectful initializer still refuses it.
[TestFixture]
public sealed class InitializedStaticPropertyReadTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public static class Cache
        {
            private static int _hits = 5;
            public static System.Collections.Generic.List<int> Items { get; } = new System.Collections.Generic.List<int>();
            public static int Hits { get; set; } = 5;
            public static int Misses => _hits;
            public static int Total { get { return _hits; } }
        }
        public static class Loud
        {
            public static int Count { get; set; }
            static Loud() { System.Console.WriteLine(); }
        }
        public static class Eager
        {
            public static int Count { get; set; } = Touch();
            private static int Touch() { System.Console.WriteLine(); return 1; }
        }
        public sealed class Box { public int Value; }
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
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Misses >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Total >= 0 ? x + 1 : x + 1; }"
    )]
    // A static auto-property on a type with an explicit static constructor runs
    // as an unknown call at the access, so an independent postcondition holds.
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Loud.Count >= 0 ? x + 1 : x + 1; }"
    )]
    public async Task AdmittedInitializerStaticPropertiesAreRead(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The value is not known, the read is a read of static state, the
    // initializer allocates, and an effectful initializer is not admitted.
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); return Cache.Hits; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); return Cache.Misses; }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() != null); return Cache.Items; }")]
    [TestCase("[EnforcePure] public static int M() { return Cache.Hits; }")]
    [TestCase("[EnforcePure] public static int M() { return Cache.Total; }")]
    [TestCase("[EnforcePure] public static object M() { return Cache.Items; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Cache.Hits; }")]
    // An explicit static constructor runs as an opaque call with all effects,
    // and a beforefieldinit effectful initializer stays refused.
    [TestCase("[DoesNotThrow] public static int M() { return Loud.Count; }")]
    [TestCase("[EnforcePure] public static int M() { return Loud.Count; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Loud.Count; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; var _ = Loud.Count; return before == b.Value ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Eager.Count >= 0 ? x + 1 : x + 1; }"
    )]
    public async Task TheReadStaysConservative(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Boxing the result of an unsupported lifted user-defined conversion to
    // bool? inside a try block is approximated as an object rather than as a
    // bool?, keeping the claim unknown instead of failing type checking.
    [TestCase(
        "public static object M(J? j) { Contract.Ensures(true); try { return (bool?)j; } catch (System.ArgumentException) { return null; } }"
    )]
    [TestCase("public static object M(J? j) { Contract.Ensures(true); return (bool?)j; }")]
    public async Task ABoxedUnsupportedNullableIsApproximatedAsTheBox(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, "public struct J { public static explicit operator bool(J v) { return false; } }\n");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string extra = "")
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(extra);
        using var project = await ShadowTestProject.CreateAsync(Types + extra + "\npublic static class C { " + member + " }\n");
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
