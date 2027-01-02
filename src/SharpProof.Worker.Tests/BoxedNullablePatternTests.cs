using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class BoxedNullablePatternTests
{
    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return (o is int) == x.HasValue; }"
    )]
    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return (o != null) == x.HasValue; }"
    )]
    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return (o != null) == (x != null); }"
    )]
    [TestCase(
        "public static bool M(bool b) { Contract.Ensures(Contract.Result<bool>()); int? x = b ? 5 : null; object o = x; return (o is int) == x.HasValue; }"
    )]
    public async Task BoxedNullableMatchesHasValueWithoutWorkerFailure(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (response, result) = await VerifyAsync(member);

        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            $"FailureReason={response.FailureReason}; Errors={string.Join("; ", response.Errors)}"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is int; }"
    )]
    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return (o is int) != x.HasValue; }"
    )]
    [TestCase(
        "public static bool M(int? x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return (o is long) == x.HasValue; }"
    )]
    public async Task BoxedNullableNegativeControlsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (response, result) = await VerifyAsync(member);

        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            $"FailureReason={response.FailureReason}; Errors={string.Join("; ", response.Errors)}"
        );
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<(WorkerVerifyResponse Response, WorkerClaimResult Result)> VerifyAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes;\npublic sealed class C { " + member + " }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return (response, response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId));
    }
}
