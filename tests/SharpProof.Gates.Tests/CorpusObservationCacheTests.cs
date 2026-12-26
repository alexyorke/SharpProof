using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class CorpusObservationCacheTests
{
    [Test]
    public async Task WaiterCanCancelWhileOwnerIsPreparingTheComputation()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var id = Guid.NewGuid().ToString("N");
        var item = new CorpusCase(id, id, CorpusVariant.Baseline, "effects", CorpusVerdict.Unknown,
            CorpusSupport.Supported, "class C {}");
        var expected = new CorpusObservation(id, CorpusVerdict.Unknown, AnalyzerSemanticOutcome.Unknown, []);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var waiter = new CancellationTokenSource();
        var first = Task.Run(() => CorpusObservationCache.GetOrComputeSyntheticAsync(item, () =>
        {
            entered.SetResult();
            release.Wait(token);
            return Task.FromResult(expected);
        }, token), token);
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            Assert.That(await Task.WhenAny(entered.Task, first).WaitAsync(timeout, token), Is.SameAs(entered.Task));
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Task.Run(() =>
            {
                var result = CorpusObservationCache.GetOrComputeSyntheticAsync(item,
                    () => throw new InvalidOperationException(), waiter.Token);
                waiting.SetResult();
                return result;
            }, token);
            await waiting.Task.WaitAsync(timeout, token);
            await waiter.CancelAsync();
            await Assert.ThatAsync(() => second.WaitAsync(timeout, token),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            release.Set();
            await first.WaitAsync(timeout, token);
        }
    }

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
