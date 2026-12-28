using System.Runtime.InteropServices;

namespace SharpProof.Worker;

// The request's verification lanes share a bounded set of canonical proof
// cores. The store never retains an IR factory, source location or model.
internal sealed class ScalarProofStore : IScalarProofCache
{
    private const int Capacity = 512;
    private readonly object _gate = new();
    private readonly Dictionary<string, ImmutableArray<int>> _entries = new(StringComparer.Ordinal);
    private bool _dirty;

    private static string Digest(string key)
    {
        key = ArgumentNullGuard.NotNull(key, nameof(key));
        // The short comparison key contains raw UTF-16 code units, including
        // possible unpaired surrogates. Text encoding could collapse them.
        return Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(key.AsSpan())));
    }

    public ImmutableArray<int> Read(string key)
    {
        var digest = Digest(key);
        lock (_gate)
        { return _entries.TryGetValue(digest, out var positions) ? positions : default; }
    }

    public void Remember(string key, ImmutableArray<int> positions)
    {
        key = ArgumentNullGuard.NotNull(key, nameof(key));
        RepositoryParameterGuard.RequireInitialized(positions.IsDefault, nameof(positions), "Proof positions must be initialized.");
        var digest = Digest(key);
        lock (_gate)
        {
            if (_entries.Count < Capacity && _entries.TryAdd(digest, positions))
            { _dirty = true; }
        }
    }

    internal string? Serialize(string scope)
    {
        scope = ArgumentNullGuard.NotNull(scope, nameof(scope));
        lock (_gate)
        {
            if (!_dirty)
            { return null; }
            var payload = JsonSerializer.Serialize(_entries.OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal));
            return Digest(scope + payload) + payload;
        }
    }

    internal static ScalarProofStore Deserialize(string scope, string contents)
    {
        scope = ArgumentNullGuard.NotNull(scope, nameof(scope));
        contents = ArgumentNullGuard.NotNull(contents, nameof(contents));
        var store = new ScalarProofStore();
        if (contents.Length <= 64 || !contents.StartsWith(Digest(string.Concat(scope.AsSpan(), contents.AsSpan(64))), StringComparison.Ordinal))
        { return store; }
        var entries = JsonSerializer.Deserialize<Dictionary<string, ImmutableArray<int>>>(contents.Substring(64));
        if (entries is null || entries.Count > Capacity)
        { return store; }
        foreach (var entry in entries)
        {
            if (entry.Key.Length == 64 && !entry.Value.IsDefault && entry.Value.Length <= 64 &&
                entry.Value.All(static index => index is >= 0 and < 64))
            { store._entries.Add(entry.Key, entry.Value); }
        }
        return store;
    }
}
