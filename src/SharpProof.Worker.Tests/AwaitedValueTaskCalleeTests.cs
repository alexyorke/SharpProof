using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An awaited generic source callee returning a ValueTask of a constructed type is not expanded. Its call is an unknown call and
// its await an unknown await, which may do anything, throw anything and allocate. A claim is therefore proved only by what the
// caller does without that call, such as a path that never reaches it, and is never refuted by what the callee would do.
[TestFixture]
public sealed class AwaitedValueTaskCalleeTests
{
    private const string Types = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public sealed class Cell<T> { public int Count; public T? Value; }
        public static class Gen
        {
            public static int S;
            public static async ValueTask<Cell<T>> Make<T>(int x) { await Task.Yield(); return new Cell<T>(); }
            public static async ValueTask<Cell<T>> Store<T>(int x) { S = x; return new Cell<T>(); }
            public static async ValueTask<Cell<T>> Fail<T>(int x) { throw new System.InvalidOperationException("x"); }
            public static async ValueTask<Cell<T>> Positive<T>(int x) { Contract.Requires(x > 0); return new Cell<T>(); }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
            public static async ValueTask Pooled() { S = 1; }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
            public static async ValueTask<int> PositivePooled(int x) { Contract.Requires(x > 0); return x; }
        }
        """;

    // The awaited call is on a path no input takes.
    [TestCase(
        "[EnforcePure] public static async Task M(int x) { if (x > 0) { return; } if (x <= 0) { return; } await Gen.Pooled(); }",
        "Proven"
    )]
    [TestCase("[EnforcePure] public static async Task M() { await Gen.Pooled(); }", "Unknown")]
    [TestCase(
        "[EnforcePure] public static async Task M(int x) { if (x > 0) { return; } if (x <= 0) { return; } await Gen.PositivePooled(x); }",
        "Unknown"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (await Gen.Make<string>(x).ConfigureAwait(false)).Count; }",
        "Proven"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (await Gen.Store<int>(x)).Count; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (await Gen.Fail<int>(x)).Count; }",
        "Proven"
    )]
    // The call is reached: it may do, throw and allocate anything, and no replay shows what the callee does.
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { return (await Gen.Make<string>(x).ConfigureAwait(false)).Count; }",
        "Unknown"
    )]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return (await Gen.Store<int>(x)).Count; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(int x) { return (await Gen.Fail<int>(x)).Count; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(int x) { return (await Gen.Make<int>(x)).Count; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static async Task<int> M(int x) { return (await Gen.Make<int>(x)).Count; }", "Unknown")]
    // A callee with an entry clause is not run as an unknown call, so its caller is not lowered.
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (await Gen.Positive<int>(x)).Count; }",
        "Unknown"
    )]
    public async Task AnAwaitedGenericValueTaskCalleeIsAnUnknownCall(string member, string outcome)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
