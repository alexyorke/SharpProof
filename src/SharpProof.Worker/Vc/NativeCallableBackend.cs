namespace SharpProof.Worker;

// A verification lane calls this backend sequentially. Each new callable
// factory retires the preceding native session while retaining its resource
// count, so method meters can use one monotonic reader across the lane.
internal sealed class NativeCallableBackend : ISmtBackend, IDisposable
{
    private static int s_nativeProbed;
    private readonly IrSmtBackendOptions _options;
    private CallableSolverSession? _session;
    private IrFactory? _factory;
    private long _completedResourceCount;
    private bool _disposed;

    internal NativeCallableBackend(IrSmtBackendOptions options)
    {
        _options = ArgumentNullGuard.NotNull(options, nameof(options));
        // Match the existing worker's eager native-library availability check once per process.
        if (Volatile.Read(ref s_nativeProbed) == 0)
        {
            using var probe = new Microsoft.Z3.Context();
            Volatile.Write(ref s_nativeProbed, 1);
        }
    }

    internal long ConsumedResourceCount => _completedResourceCount + (_session?.ConsumedResourceCount ?? 0);
    internal IScalarProofCache? SharedProofs { get; set; }

    public Task<BackendCheckResult> CheckAsync(VerificationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(query, nameof(query));
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
#endif
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(query.Factory, _factory))
        {
            RetireSession();
            var factory = query.Factory;
            _session = new CallableSolverSession(factory, _options)
            {
                SharedProofs = SharedProofs,
                ConcreteOpaqueValueProvider = term => PassiveCallableVcPlan.ObserveDefaultComparerValue(factory, term, PassiveCallableVcPlan.ReadDefaultComparer)
            };
            _factory = factory;
        }
        var session = _session ?? throw new InvalidOperationException("No callable solver session is bound to the query factory.");
        return session.CheckAsync(query, cancellationToken);
    }

    private void RetireSession()
    {
        var prior = _session;
        _session = null;
        _factory = null;
        if (prior != null)
        {
            _completedResourceCount += prior.ConsumedResourceCount;
            prior.Dispose();
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            RetireSession();
        }
        GC.SuppressFinalize(this);
    }
}
