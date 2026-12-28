using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A delegate over a static framework method: creating it runs nothing, and
// invoking it is unknown.
[TestFixture]
public sealed class FrameworkMethodGroupTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Func<int, int> f = Math.Abs; return 1; }", "Proven")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); Func<int, int> f = Math.Abs; return f(-2); }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(!Contract.Result<bool>()); Func<int, int> f = Math.Abs; Func<int, int> g = Math.Abs; return f == g; }",
        "Unknown"
    )]
    public async Task ClaimsOverAFrameworkMethodDelegate(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
