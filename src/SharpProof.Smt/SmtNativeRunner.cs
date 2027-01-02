namespace SharpProof.Smt;

internal sealed class SmtNativeRunner : IDisposable
{
    private readonly Context _context;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly TaskCompletionSource<bool> _checksDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _retireAfterFailure;
    private readonly Action? _disposeOwned;
    private int _activeCheckCount;
    private int _disposeStarted;
    private Task? _disposeTask;
    private int _retired;

    internal SmtNativeRunner(Func<Context> createContext, bool retireAfterFailure = false, Action? disposeOwned = null)
    {
        _context = ArgumentNullGuard.NotNull(
            ArgumentNullGuard.NotNull(createContext, nameof(createContext))(), nameof(createContext));
        _retireAfterFailure = retireAfterFailure;
        _disposeOwned = disposeOwned;
    }

    internal Context Context => _context;

    internal Task<BackendCheckResult> CheckAsync(Func<BackendCheckResult> check, CancellationToken cancellationToken)
    {
        check = ArgumentNullGuard.NotNull(check, nameof(check));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifecycleLock)
        {
            if (_disposeStarted != 0)
            {
                return Task.FromResult(BackendCheckResult.Unknown(BackendFailureReason.Unavailable));
            }
            _activeCheckCount++;
        }
        return CheckSerializedAsync(check, cancellationToken);
    }

    private async Task<BackendCheckResult> CheckSerializedAsync(Func<BackendCheckResult> check, CancellationToken cancellationToken)
    {
        var gateAcquired = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _retired) != 0 || Volatile.Read(ref _disposeStarted) != 0)
                {
                    return BackendCheckResult.Unknown(BackendFailureReason.Unavailable);
                }
                using var registration = cancellationToken.Register(static state => { state = RepositoryParameterGuard.NotNull(state, nameof(state)); ((SmtNativeRunner)state).Interrupt(); }, this);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = check();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_retireAfterFailure && result.FailureReason is BackendFailureReason.Timeout or BackendFailureReason.InfrastructureFailure)
                    {
                        Interlocked.Exchange(ref _retired, 1);
                    }
                    return result;
                }
                catch (OperationCanceledException)
                {
                    RetireIfRequired();
                    throw;
                }
                catch (SmtResourceLimitException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return BackendCheckResult.Unknown(BackendFailureReason.ResourceLimit);
                }
                catch (UnsupportedIrEncodingException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return BackendCheckResult.Unknown(BackendFailureReason.UnsupportedEncoding);
                }
                catch (Exception exception) when (exception is Z3Exception or InvalidOperationException or ArgumentException or ArithmeticException)
                {
                    RetireIfRequired();
                    if (cancellationToken.IsCancellationRequested)
                    {
                        RetireIfRequired();
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return BackendCheckResult.Unknown(BackendFailureReason.InfrastructureFailure);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (gateAcquired)
            {
                _gate.Release();
            }
            lock (_lifecycleLock)
            {
                _activeCheckCount--;
                if (_disposeStarted != 0 && _activeCheckCount == 0)
                {
                    _checksDrained.TrySetResult(true);
                }
            }
        }
    }

    private void Interrupt()
    {
        RetireIfRequired();
        _context.Interrupt();
    }

    private void RetireIfRequired()
    {
        if (_retireAfterFailure)
        {
            Interlocked.Exchange(ref _retired, 1);
        }
    }

    public void Dispose() => DisposeAsync().GetAwaiter().GetResult();

    public Task DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask is not null)
            {
                return _disposeTask;
            }
            _disposeStarted = 1;
            if (_activeCheckCount == 0)
            {
                _checksDrained.TrySetResult(true);
            }
            _disposeTask = DisposeCoreAsync();
            return _disposeTask;
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _checksDrained.Task.ConfigureAwait(false);
        try
        {
            _disposeOwned?.Invoke();
        }
        finally
        {
            _context.Dispose();
            _gate.Dispose();
        }
    }
}
