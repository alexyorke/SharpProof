using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NightlyAllocationRegressionTests
{
    [TestCase("")]
    [TestCase("Contract.Requires(true);")]
    [TestCase("Contract.Requires(true || values != null);")]
    public async Task ExplicitExceptionObjectCannotProveZeroAllocations(string requires)
    {
        var source =
            "using System; using SharpProof.Attributes; public static class C { "
            + "[ZeroAllocations] public static int Target(int[]? values) { "
            + requires
            + " throw new ArgumentException(\"m\"); } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var prepared = preparations.Single();

        Assert.That(prepared.Total, Is.Not.Null);
        Assert.That(prepared.Total!.EffectsCompleteAtEntry, Is.True);
        Assert.That(prepared.Total.ValidEffectClaimIds, Does.Contain(prepared.EffectClaims.Single().ClaimId));
        Assert.That(prepared.Entry.ClaimIds, Does.Contain(prepared.EffectClaims.Single().ClaimId));

        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
        Assert.That(claim.EffectWitness, Is.Not.Null);
    }
}
