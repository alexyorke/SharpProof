using System.Runtime.InteropServices;

namespace SharpProof.Host;

/// <summary>Links console interrupts to a token for an executable entry point.</summary>
internal sealed class ConsoleCancellationScope : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly ConsoleCancelEventHandler _handler;
    private readonly PosixSignalRegistration? _terminate;
    private bool _disposed;
    private int _activeCancellations;

    public ConsoleCancellationScope() : this(handleTermination: false, parentToken: null)
    {
    }

    internal ConsoleCancellationScope(bool handleTermination, CancellationToken cancellationToken)
        : this(handleTermination, (CancellationToken?)cancellationToken)
    {
    }

    private ConsoleCancellationScope(bool handleTermination, CancellationToken? parentToken)
    {
        _source = parentToken.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(parentToken.Value)
            : new CancellationTokenSource();
        _handler = (_, eventArgs) =>
        {
            ArgumentNullException.ThrowIfNull(eventArgs);
            eventArgs.Cancel = true;
            Cancel();
        };
        Console.CancelKeyPress += _handler;
        if (handleTermination)
        {
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                ArgumentNullException.ThrowIfNull(context);
                context.Cancel = true;
                Cancel();
            });
        }
    }

    public CancellationToken Token => _source.Token;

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
        _terminate?.Dispose();
        if (disposeSource)
        {
            _source.Dispose();
        }
    }
}
