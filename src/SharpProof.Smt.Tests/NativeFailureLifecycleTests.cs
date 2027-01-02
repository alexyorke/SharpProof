using System.Collections.Immutable;
using Microsoft.Z3;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class NativeFailureLifecycleTests
{
    [Test]
    public async Task CancellationDuringInvalidNativeConfigurationPreservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: true);

        await Assert.ThatAsync(
            async () =>
                await runner.CheckAsync(
                    () =>
                    {
                        cancellation.Cancel();
                        using var invalidSort = runner.Context.MkBitVecSort(0);
                        return BackendCheckResult.Unsatisfiable([]);
                    },
                    cancellation.Token
                ),
            Throws.TypeOf<OperationCanceledException>()
        );

        var later = await runner.CheckAsync(() => BackendCheckResult.Unsatisfiable([]), TestContext.CurrentContext.CancellationToken);

        Assert.That(later.FailureReason, Is.EqualTo(BackendFailureReason.Unavailable));
    }

    [Test]
    public async Task ActualNativeTimeoutRetiresThePersistentRunner()
    {
        await using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: true);
        using var solver = runner.Context.MkSolver();
        using var owner = new Z3ExpressionOwner();
        const int holes = 20;
        var placementsBuilder = ImmutableArray.CreateBuilder<ImmutableArray<BoolExpr>>(holes + 1);
        for (var pigeon = 0; pigeon <= holes; pigeon++)
        {
            var rowBuilder = ImmutableArray.CreateBuilder<BoolExpr>(holes);
            for (var hole = 0; hole < holes; hole++)
            {
                rowBuilder.Add(owner.Own(runner.Context.MkBoolConst($"p{pigeon}h{hole}")));
            }
            var row = rowBuilder.ToImmutable();
            placementsBuilder.Add(row);
            solver.Assert(owner.Own(runner.Context.MkOr(row.ToArray())));
        }
        var placements = placementsBuilder.ToImmutable();
        for (var hole = 0; hole < holes; hole++)
        {
            for (var first = 0; first <= holes; first++)
            {
                for (var second = first + 1; second <= holes; second++)
                {
                    solver.Assert(
                        owner.Own(runner.Context.MkNot(owner.Own(runner.Context.MkAnd(placements[first][hole], placements[second][hole]))))
                    );
                }
            }
        }
        using var parameters = runner.Context.MkParams();
        parameters.Add("timeout", 1u);
        solver.Parameters = parameters;

        var timedOut = await runner.CheckAsync(
            () =>
            {
                Assert.That(solver.Check(), Is.EqualTo(Status.UNKNOWN));
                return BackendCheckResult.Unknown(SmtNativeUtilities.ClassifyUnknown(solver.ReasonUnknown));
            },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(timedOut.FailureReason, Is.EqualTo(BackendFailureReason.Timeout));

        var later = await runner.CheckAsync(() => BackendCheckResult.Unsatisfiable([]), TestContext.CurrentContext.CancellationToken);

        Assert.That(later.FailureReason, Is.EqualTo(BackendFailureReason.Unavailable));
    }

    [Test]
    public async Task ConcurrentChecksExecuteSeriallyOnSameRunner()
    {
        await using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: true);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;

        void Enter()
        {
            var current = Interlocked.Increment(ref active);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxActive);
                if (current <= observed)
                {
                    break;
                }
            }
            while (Interlocked.CompareExchange(ref maxActive, current, observed) != observed);
        }

        var first = runner.CheckAsync(
            () =>
            {
                Enter();
                try
                {
                    firstEntered.SetResult();
                    Assert.That(releaseFirst.Task.Wait(TimeSpan.FromSeconds(5)), Is.True);
                    return BackendCheckResult.Unsatisfiable([]);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            TestContext.CurrentContext.CancellationToken
        );

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = runner.CheckAsync(
            () =>
            {
                Enter();
                try
                {
                    secondStarted.TrySetResult();
                    return BackendCheckResult.Unsatisfiable([]);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            TestContext.CurrentContext.CancellationToken
        );

        var overlapped = await Task.WhenAny(secondStarted.Task, Task.Delay(TimeSpan.FromMilliseconds(200))) == secondStarted.Task;
        releaseFirst.TrySetResult();

        var results = await Task.WhenAll(first, second);

        Assert.That(overlapped, Is.False);
        Assert.That(maxActive, Is.EqualTo(1));
        Assert.That(results.All(result => result.Status == BackendCheckStatus.Unsatisfiable), Is.True);
    }

    [Test]
    public async Task DisposeAsyncWaitsForInFlightCheckAndRejectsSubsequentChecks()
    {
        var disposeCount = 0;
        var checkCompleted = 0;
        var disposeSawCheckCompleted = false;
        var runner = new SmtNativeRunner(
            static () => new Context(),
            retireAfterFailure: true,
            disposeOwned: () =>
            {
                Interlocked.Increment(ref disposeCount);
                disposeSawCheckCompleted = Volatile.Read(ref checkCompleted) == 1;
            }
        );

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = runner.CheckAsync(
            () =>
            {
                entered.SetResult();
                Assert.That(release.Task.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Interlocked.Exchange(ref checkCompleted, 1);
                return BackendCheckResult.Unsatisfiable([]);
            },
            TestContext.CurrentContext.CancellationToken
        );

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeOne = runner.DisposeAsync();
        var disposeTwo = runner.DisposeAsync();

        Assert.That(disposeOne.IsCompleted, Is.False);
        Assert.That(disposeTwo.IsCompleted, Is.False);

        var rejected = await runner.CheckAsync(() => BackendCheckResult.Unsatisfiable([]), TestContext.CurrentContext.CancellationToken);
        Assert.That(rejected.FailureReason, Is.EqualTo(BackendFailureReason.Unavailable));

        release.SetResult();
        await Task.WhenAll(inFlight, disposeOne, disposeTwo);

        Assert.That(disposeCount, Is.EqualTo(1));
        Assert.That(disposeSawCheckCompleted, Is.True);
    }

    [Test]
    public async Task CancellationWhileQueuedDoesNotRetireRunner()
    {
        await using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: true);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = runner.CheckAsync(
            () =>
            {
                firstEntered.SetResult();
                Assert.That(releaseFirst.Task.Wait(TimeSpan.FromSeconds(5)), Is.True);
                return BackendCheckResult.Unsatisfiable([]);
            },
            TestContext.CurrentContext.CancellationToken
        );

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var queuedCancellation = new CancellationTokenSource();
        var queued = runner.CheckAsync(
            () => BackendCheckResult.Unsatisfiable([]),
            queuedCancellation.Token
        );

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        queuedCancellation.Cancel();

        await Assert.ThatAsync(async () => await queued, Throws.InstanceOf<OperationCanceledException>());

        releaseFirst.SetResult();
        var firstResult = await first;
        Assert.That(firstResult.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));

        var later = await runner.CheckAsync(() => BackendCheckResult.Unsatisfiable([]), TestContext.CurrentContext.CancellationToken);
        Assert.That(later.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
    }
}
