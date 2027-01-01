using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ParamsConstructorTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public sealed class Bag { public static int Made; public int Size = 2; "
        + "public Bag(params string[] names) { Size = names.Length; Made++; } } ";

    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); var bag = new Bag(s, s); return bag.Size; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 3); var bag = new Bag(s, s, s); return bag.Size; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); var bag = new Bag(s, s, s); return bag.Size; }",
        "Refuted"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0); Bag.Made = 0; var bag = new Bag(s); return Bag.Made; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); var bag = new Bag(s, s); return 1; }",
        "Proven"
    )]
    public async Task ClaimsAfterAParamsConstructor(string member, string outcome)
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
