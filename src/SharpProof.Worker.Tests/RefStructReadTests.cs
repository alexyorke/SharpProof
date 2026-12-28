using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A plain value read from a ref struct is unknown: the verifier models none of
// its contents.
[TestFixture]
public sealed class RefStructReadTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public ref struct R { public int Field; public int Value { get; set; } public static int Count; } ";

    [TestCase("public static int M(R r) { Contract.Ensures(Contract.Result<int>() == 0); var x = r.Value; return 0; }", "Proven")]
    [TestCase("public static int M(R r) { Contract.Ensures(Contract.Result<int>() == 0); return r.Value; }", "Unknown")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var r = new R(); r.Value = 3; return r.Value; }",
        "Unknown"
    )]
    [TestCase("public static bool M(R r) { Contract.Ensures(Contract.Result<bool>()); return r.Field == r.Value; }", "Unknown")]
    public async Task ClaimsOverAReadFromARefStruct(string member, string outcome)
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
