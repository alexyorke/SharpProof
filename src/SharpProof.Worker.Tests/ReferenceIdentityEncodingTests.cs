using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ReferenceIdentityEncodingTests
{
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return object.ReferenceEquals(Array.Empty<object>(), Array.Empty<string>()) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return object.ReferenceEquals(Array.Empty<string[]>(), Array.Empty<object[]>()) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return object.ReferenceEquals(Array.Empty<int>(), Array.Empty<string>()) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return object.ReferenceEquals(Array.Empty<object>(), Array.Empty<object>()) ? 1 : 0; }"
    )]
    public async Task EmptyArraySingletonsKeepTheirIdentity(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return object.ReferenceEquals(Array.Empty<object>(), Array.Empty<string>()) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return object.ReferenceEquals(Array.Empty<object>(), Array.Empty<object>()) ? 1 : 0; }"
    )]
    public async Task EmptyArraySingletonIdentityRefutesTheWrongClaim(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string source = "using System;\nusing SharpProof.Attributes;\npublic static class C { " + "";
        using var project = await ShadowTestProject.CreateAsync(source + member + " }\n", cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
