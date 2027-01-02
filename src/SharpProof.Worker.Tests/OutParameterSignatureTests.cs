using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class OutParameterSignatureTests
{
    [TestCase(
        "[DoesNotThrow] public static bool M(string s, out int a, out int b) { Contract.Requires(s != null); a = s.Length; b = a + 1; return b == a + 1; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(string s, out int a, out long b) { Contract.Requires(s != null); a = s.Length; b = a; return b == a; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(string s, out int a, out int b) { a = s.Length; b = a + 1; return true; }",
        "Refuted"
    )]
    public async Task ClaimsOverAMultiOutSignature(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(
            "using System;\nusing SharpProof.Attributes;\n"
            + "public static class Subject { " + member + " }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("Subject.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
