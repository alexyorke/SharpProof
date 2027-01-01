using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringObservationStateTests
{
    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); hook(); return n;")]
    [TestCase(
        "Contract.Requires(n != null && n.Length == 4); Contract.Ensures(Contract.Result<int>() == 4); hook(); return n.Length;",
        "int"
    )]
    [TestCase(
        "Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<bool>()); string copy = n; hook(); return copy == \"aaaa\";",
        "bool"
    )]
    [TestCase(
        "Contract.Requires(n == \"ok\"); Contract.Ensures(Contract.Result<string>() == \"ok\"); try { hook(); throw new System.InvalidOperationException(\"bad\"); } catch (System.InvalidOperationException) { return n; }"
    )]
    [TestCase(
        "Contract.Requires(n == \"ok\"); Contract.Ensures(Contract.Result<string>() == Contract.Old(n)); try { return n; } finally { hook(); }"
    )]
    [TestCase(
        "Contract.Requires(n == \"ok\"); Contract.Ensures(Contract.Result<string>() == \"ok\"); if (n.Length > 0) hook(); return n;"
    )]
    public async Task UnknownWritesCannotPreserveEntryStringObservations(string body, string resultType = "string")
    {
        var result = await VerifyAsync(body, resultType);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); return n;", "string")]
    [TestCase("Contract.Requires(n != null && n.Length == 4); Contract.Ensures(Contract.Result<int>() == 4); return n.Length;", "int")]
    [TestCase(
        "Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<bool>()); bool before = n == \"aaaa\"; hook(); return before;",
        "bool"
    )]
    [TestCase("Contract.Requires(n != null); Contract.Ensures(Contract.Result<bool>()); hook(); return n != null;", "bool")]
    [TestCase("Contract.Ensures(Contract.Result<int>() == 7); hook(); return 7;", "int")]
    [TestCase(
        "Contract.Ensures(Contract.Result<string>() == \"ok\"); if (n != \"ok\") { hook(); throw new System.InvalidOperationException(\"bad\"); } return n;",
        "string",
        true
    )]
    [TestCase(
        "Contract.Ensures(Contract.Result<string>() == Contract.Old(n)); System.ArgumentNullException.ThrowIfNull(n); return n;",
        "string",
        true
    )]
    [TestCase(
        "Contract.Ensures(Contract.Result<string>().Length > 0); if (n == null || n.Length == 0) { hook(); throw new System.InvalidOperationException(\"bad\"); } return n;",
        "string",
        true
    )]
    public async Task UnchangedObservationsAndScalarFactsRemainAvailable(string body, string resultType, bool requirePlan = false)
    {
        var result = await VerifyAsync(body, resultType, requirePlan);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AFalsePostconditionOnTheNormalBranchIsRefuted()
    {
        var result = await VerifyAsync(
            "Contract.Ensures(Contract.Result<string>() == \"ok\"); if (n != \"ok\") { hook(); throw new System.InvalidOperationException(\"bad\"); } return \"wrong\";",
            "string"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string body, string resultType, bool requirePlan = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(resultType);
        var source =
            "using SharpProof.Attributes; public static class C { public static "
            + resultType
            + " M(string n, System.Action hook) { "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        if (requirePlan)
        {
            var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single());
            Assert.That(candidate, Is.Not.Null);
            var built = PassiveCallableVcBuilder.TryBuild(candidate!, out var plan, out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken);
            Assert.That(built, Is.True, reason.ToString());
            Assert.That(plan, Is.Not.Null);
        }

        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            response.FailureReason
            + "; "
            + string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
            + "; "
            + string.Join("; ", response.ClaimResults.Select(static item => item.Outcome + ":" + item.Reason))
        );
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
