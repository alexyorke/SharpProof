using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An awaited source Task callee whose frame cannot be prepared, such as a recursive call, is an unknown call and its await an
// unknown await. A claim is proved only by what the caller does without that call, and is never refuted by the callee.
[TestFixture]
public sealed class AwaitedTaskCalleeTests
{
    private const string Types = """
        using System;
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public static class Gen
        {
            public static async Task<int> Size<T>(ArraySegment<T> items) { return items.Count; }
            public static async Task<int> Positive<T>(ArraySegment<T> items, int x) { Contract.Requires(x > 0); return x; }
        }
        """;

    // The awaited call is on a path no input takes.
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return await M(x - 1); }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static async Task<int> M(ArraySegment<int> s, int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return await Gen.Size(s); }",
        "Proven"
    )]
    // The call is reached: it may do and throw anything, and no replay shows what the callee does.
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return x > 0 ? await M(x - 1) : 0; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(ArraySegment<int> s) { return await Gen.Size(s); }", "Unknown")]
    // A callee with an entry clause is not run as an unknown call, so its caller is not lowered.
    [TestCase(
        "[DoesNotThrow] public static async Task<int> M(ArraySegment<int> s, int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return await Gen.Positive(s, x); }",
        "Unknown"
    )]
    public async Task AnAwaitedTaskCalleeWithoutAFrameIsAnUnknownCall(string member, string outcome)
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
