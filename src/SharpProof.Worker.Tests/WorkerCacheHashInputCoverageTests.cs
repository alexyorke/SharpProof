using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [TestCase("")]
    [TestCase("not-a-sha256")]
    [TestCase("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public async Task CacheReadRejectsAnInvalidHashAndPreservesTheRealCachedResult(string inputHash)
    {
        ArgumentNullException.ThrowIfNull(inputHash);

        using var project = await TestProject.CreateAsync(RefutationSource);
        var request = await project.CreateRequestAsync(cacheEnabled: true);
        using var worker = SharpProofWorker.Create(request.Budgets);
        var original = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        AssertClaimVerdict(original, WorkerClaimOutcome.Refuted);

        Assert.That(original.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));

        var snapshot = await WorkerInputSnapshot.LoadAsync(
            request,
            await WorkerCacheIdentity.GetCurrentAsync(TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(snapshot.InputHash, Is.EqualTo(original.InputHash));

        var manifest = snapshot.CompilerManifest.Manifest;
        var cache = new VerificationCache(project.CacheDirectory, request.Cache.MaximumBytes);

        await Assert.ThatAsync(
            async () =>
            {
                await cache.TryReadAsync(inputHash, manifest, request.Budgets, TestContext.CurrentContext.CancellationToken);
            },
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("inputHash")
                .And.Message.Contains("A SHA-256 input hash is required")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.LastReadUnavailable, Is.False);
        }

        var restored = await cache.TryReadAsync(
            snapshot.InputHash,
            manifest,
            request.Budgets,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(restored, Is.Not.Null);
        AssertClaimVerdict(restored!, WorkerClaimOutcome.Refuted);

        Assert.That(WorkerProtocolJson.Validate(restored!, snapshot.InputHash, manifest).IsValid, Is.True);
    }
}
