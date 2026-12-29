using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AsyncReferenceCaptureTests
{
    private const string Types =
        "using System;\nusing System.Threading.Tasks;\nusing SharpProof.Attributes;\n"
        + "public sealed class Box { public int Value; }\n"
        + "public static class Runner { public static Task Run(Func<int> read) => Task.CompletedTask; }\n";

    [TestCase("await Runner.Run(() => box.Value); return Positive(1);", "Proven")]
    [TestCase("await Runner.Run(() => box.Value); return Positive(0);", "Unknown")]
    [TestCase(
        "var own = new Box { Value = 3 }; var before = own.Value; await Runner.Run(() => own.Value); return Positive(before);",
        "Proven"
    )]
    [TestCase(
        "var own = new Box { Value = 3 }; var alias = own; await Runner.Run(() => own.Value); return Positive(alias.Value);",
        "Unknown"
    )]
    [TestCase("var own = new Box { Value = 3 }; await Runner.Run(() => own.Value); return Positive(own.Value);", "Unknown")]
    [TestCase("var own = new Box(); var first = own; await Runner.Run(() => own.Value); return Positive(own == first ? 1 : 0);", "Unknown")]
    [TestCase(
        "var own = new Box(); await Runner.Run(() => own.Value); var first = own; var second = own; return Positive(first == second ? 1 : 0);",
        "Proven"
    )]
    public async Task ClaimsAroundACapturedObject(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + "public static class C { public static int Positive(int x) { Contract.Requires(x > 0); return x; } "
                + "public static async Task<int> Caller(Box box) { "
                + body
                + " } }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("Caller", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
