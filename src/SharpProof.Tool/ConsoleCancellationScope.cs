namespace SharpProof.Tool;

internal sealed class ConsoleCancellationScope : IDisposable
{
    private bool _disposed;
    private int _activeCancellations;
    private readonly CancellationTokenSource _source = new();
    private readonly ConsoleCancelEventHandler _handler;

    internal ConsoleCancellationScope()
    {
        _handler = (_, eventArgs) =>
        {
            ArgumentNullException.ThrowIfNull(eventArgs);
            eventArgs.Cancel = true;
            Cancel();
        };
        Console.CancelKeyPress += _handler;
    }

    internal CancellationToken Token => _source.Token;

    private void Cancel()
    {
        if (_disposed)
        {
            return;
        }
        _activeCancellations++;
        try
        {
            _source.Cancel();
        }
        finally
        {
            _activeCancellations--;
            if (_disposed && _activeCancellations == 0)
            {
                _source.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        var disposeSource = _activeCancellations == 0;
        Console.CancelKeyPress -= _handler;
        if (disposeSource)
        {
            _source.Dispose();
        }
    }
}
