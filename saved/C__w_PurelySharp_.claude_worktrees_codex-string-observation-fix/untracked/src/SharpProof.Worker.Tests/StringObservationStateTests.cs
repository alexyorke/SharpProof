using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringObservationStateTests
{
    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); hook(); return n;")]
    [TestCase("Contract.Requires(n != null && n.Length == 4); Contract.Ensures(Contract.Result<int>() == 4); hook(); return n.Length;", "int")]
    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<bool>()); string copy = n; hook(); return copy == \"aaaa\";", "bool")]
    public async Task UnknownWritesCannotPreserveEntryStringObservations(string body, string resultType = "string")
    {
        var result = await VerifyAsync(body, resultType);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); return n;", "string")]
    [TestCase("Contract.Requires(n != null && n.Length == 4); Contract.Ensures(Contract.Result<int>() == 4); return n.Length;", "int")]
    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<bool>()); bool before = n == \"aaaa\"; hook(); return before;", "bool")]
    [TestCase("Contract.Requires(n != null); Contract.Ensures(Contract.Result<bool>()); hook(); return n != null;", "bool")]
    [TestCase("Contract.Ensures(Contract.Result<int>() == 7); hook(); return 7;", "int")]
    public async Task UnchangedObservationsAndScalarFactsRemainAvailable(string body, string resultType)
    {
        var result = await VerifyAsync(body, resultType);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string body, string resultType)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(resultType);
        var source = "using SharpProof.Attributes; public static class C { public static " + resultType +
            " M(string n, System.Action hook) { " + body + " } }";
        using var project = new ShadowTestProject(source);
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!;
        PassiveCallableVcBuilder.TryBuild(candidate, out _, out _, TestContext.CurrentContext.CancellationToken);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete),
            () => response.FailureReason + "; " + string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message)) +
                "; " + string.Join("; ", response.ClaimResults.Select(static item => item.Outcome + ":" + item.Reason)));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
