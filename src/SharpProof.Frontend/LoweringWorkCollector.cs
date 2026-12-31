namespace SharpProof.Frontend;

/// <summary>
/// Opt-in sink for lowering work spend. Instances exist only while a caller
/// (the analyzer complexity report) activates one; when no instance is active
/// <see cref="Current"/> is null and the spend hooks below are a single null
/// check with no allocation and no behavior change.
/// </summary>
internal sealed class LoweringWorkCollector
{
    private static readonly AsyncLocal<LoweringWorkCollector?> s_current = new();
    private readonly object _gate = new();
    private readonly Dictionary<(string File, int Line), long> _lines = new();
    private string _file;
    private int _line;

    internal LoweringWorkCollector(string file, int line, string method, string containingType)
    {
        _file = RepositoryParameterGuard.NotNull(file, nameof(file));
        _line = line;
        Method = RepositoryParameterGuard.NotNull(method, nameof(method));
        ContainingType = RepositoryParameterGuard.NotNull(containingType, nameof(containingType));
    }

    internal string Method { get; }

    internal string ContainingType { get; }

    internal long TotalSpent { get; private set; }

    /// <summary>Per-method budget mirrored from the lowering session that the analyzer drives.</summary>
    internal const int Budget = RoslynTotalProgramLowerer.MaximumRegionSteps * RoslynProgramLowering.BudgetScale;

    internal static LoweringWorkCollector? Current => s_current.Value;

    internal IDisposable Activate()
    {
        var previous = s_current.Value;
        s_current.Value = this;
        return new Scope(this, previous);
    }

    internal void SetCurrentLocation(string file, int line)
    {
        file = RepositoryParameterGuard.NotNull(file, nameof(file));
        _file = file;
        _line = line;
    }

    internal void AddSpend(int amount)
    {
        if (amount <= 0)
        { return; }
        lock (_gate)
        {
            var key = (_file, _line);
            _lines[key] = _lines.TryGetValue(key, out var spent) ? spent + amount : amount;
            TotalSpent += amount;
        }
    }

    internal ImmutableArray<(string File, int Line, long Spent)> SnapshotLines()
    {
        lock (_gate)
        {
            return _lines
                .Select(static entry => (entry.Key.File, entry.Key.Line, entry.Value))
                .ToImmutableArray();
        }
    }

    private sealed class Scope(LoweringWorkCollector owner, LoweringWorkCollector? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            { return; }
            _disposed = true;
            if (ReferenceEquals(s_current.Value, owner))
            { s_current.Value = previous; }
        }
    }
}
