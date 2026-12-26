using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class CorpusObservationCacheTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task CancellationOnlyAffectsTheRequestThatCancelled(bool cancelOwner)
    {
        var id = Guid.NewGuid().ToString("N");
        var item = new CorpusCase(id, id, CorpusVariant.Baseline, "effects", CorpusVerdict.Unknown,
            CorpusSupport.Supported, "class C {}");
        var expected = new CorpusObservation(id, CorpusVerdict.Unknown, AnalyzerSemanticOutcome.Unknown, []);
        var pending = new TaskCompletionSource<CorpusObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var first = CorpusObservationCache.GetOrComputeSyntheticAsync(item, () => pending.Task, owner.Token);
        var second = CorpusObservationCache.GetOrComputeSyntheticAsync(item, () => Task.FromResult(expected), waiter.Token);
        if (cancelOwner)
        {
            await owner.CancelAsync();
            pending.SetCanceled(owner.Token);
            await Assert.ThatAsync(() => first, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(await second, Is.SameAs(expected));
        }
        else
        {
            await waiter.CancelAsync();
            try
            {
                await Assert.ThatAsync(() => second.WaitAsync(TimeSpan.FromSeconds(2)), Throws.InstanceOf<OperationCanceledException>());
            }
            finally
            {
                pending.SetResult(expected);
            }
            Assert.That(await first, Is.SameAs(expected));
        }

        Assert.That(await CorpusObservationCache.GetOrComputeSyntheticAsync(item,
            () => throw new InvalidOperationException(), TestContext.CurrentContext.CancellationToken), Is.SameAs(expected));
        await Assert.ThatAsync(() => CorpusObservationCache.GetOrComputeSyntheticAsync(item,
            () => throw new InvalidOperationException(), new CancellationToken(canceled: true)),
            Throws.InstanceOf<OperationCanceledException>());
    }
}
