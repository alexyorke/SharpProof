using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerCachedReferenceSoundnessTests
{
    [TestCase("\"text\"")]
    [TestCase("System.Array.Empty<int>()")]
    public async Task CachedValueCannotRefuteAnImpossibleSealedClassAlias(string value)
    {
        System.ArgumentNullException.ThrowIfNull(value);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public sealed class Cell { } "
                + "public static class Subject { public static bool Target(Cell cell) { "
                + "Contract.Ensures(Contract.Result<bool>()); object cached = "
                + value
                + "; object other = cell; "
                + "return cached != other; } }",
            cacheEnabled: false
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }
}
