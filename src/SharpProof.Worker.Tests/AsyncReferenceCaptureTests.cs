using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An async method may hand a delegate over a captured object to other code,
// provided it never reads that variable once the delegate exists. The other
// code may replace what the variable holds, so nothing is claimed of it, and
// an await changes nothing the method derived before.
[TestFixture]
public sealed class AsyncReferenceCaptureTests
{
    private const string Types = "using System;\nusing System.Threading.Tasks;\nusing SharpProof.Attributes;\n" +
        "public sealed class Box { public int Value; }\n" +
        "public static class Runner { public static Task Run(Func<int> read) => Task.CompletedTask; }\n";

    [TestCase("await Runner.Run(() => box.Value); return Positive(1);", "Proven")]
    // Nothing is refuted past an unknown call.
    [TestCase("await Runner.Run(() => box.Value); return Positive(0);", "Unknown")]
    // What was read before the delegate existed stays known.
    [TestCase("var own = new Box { Value = 3 }; var before = own.Value; await Runner.Run(() => own.Value); return Positive(before);", "Proven")]
    // Another variable holding the same object: the awaited call may have written it.
    [TestCase("var own = new Box { Value = 3 }; var alias = own; await Runner.Run(() => own.Value); return Positive(alias.Value);", "Unknown")]
    public async Task ClaimsAroundACapturedObject(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = new ShadowTestProject(Types +
            "public static class C { public static int Positive(int x) { Contract.Requires(x > 0); return x; } " +
            "public static async Task<int> Caller(Box box) { " + body + " } }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("Caller", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
