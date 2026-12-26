using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpProof.Analyzer;
using SharpProof.Host;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Corpus;

// Content-addressed observation cache used to avoid repeating identical corpus
// verifications within one test process or within an explicit test-fixture
// cache directory. Every key hashes the exact source text and compilation
// options; on-disk entries additionally bind the exact hashes of the loaded
// SharpProof assemblies and native Z3 library.
internal static class CorpusObservationCache
{
    internal const string CacheDirectoryEnvironmentVariable = "SHARPPROOF_CORPUS_OBSERVATION_CACHE_DIR";
    private const string CacheSchemaVersion = "corpus-observation-cache-v1";

    private static readonly ConcurrentDictionary<string, Lazy<Task<CorpusObservation>>> SyntheticMemory =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<ImmutableArray<CorpusObservation>>>> OpenSourceMemory =
        new(StringComparer.Ordinal);
    private static readonly Lazy<string> BinaryIdentity = new(ComputeBinaryIdentity);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static async Task<CorpusObservation> GetOrComputeSyntheticAsync(
        CorpusCase item,
        Func<Task<CorpusObservation>> compute,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(compute);
        var key = ComputeSyntheticKey(item);
        return await GetOrComputeAsync(SyntheticMemory, key,
            () => LoadOrComputeSyntheticAsync(key, item.Id, compute, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ImmutableArray<CorpusObservation>> GetOrComputeOpenSourceAsync(
        OpenSourceCorpusDocument document,
        Func<Task<ImmutableArray<CorpusObservation>>> compute,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(compute);
        var key = ComputeOpenSourceKey(document);
        return await GetOrComputeAsync(OpenSourceMemory, key,
            () => LoadOrComputeOpenSourceAsync(key, document, compute, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> GetOrComputeAsync<T>(
        ConcurrentDictionary<string, Lazy<Task<T>>> cache,
        string key,
        Func<Task<T>> compute,
        CancellationToken cancellationToken)
    {
        // The factory can prepare an entire compilation before its first await.
        // Return its task immediately so waiters never block on the Lazy lock.
        var candidate = new Lazy<Task<T>>(() => Task.Run(compute, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = cache.GetOrAdd(key, candidate);
            if (ReferenceEquals(entry, candidate))
            {
                try
                {
                    return await entry.Value.ConfigureAwait(false);
                }
                catch
                {
                    cache.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
                    throw;
                }
            }

            try
            {
                return await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Only the original caller cancelled. Retry with this caller's computation.
                cache.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
            }
        }
    }

    private static async Task<CorpusObservation> LoadOrComputeSyntheticAsync(
        string key,
        string caseId,
        Func<Task<CorpusObservation>> compute,
        CancellationToken cancellationToken)
    {
        var cachePath = GetDiskCachePath("syn", key);
        if (cachePath != null && await TryReadAsync<CachedObservation>(cachePath, cancellationToken).ConfigureAwait(false) is { } cached &&
            cached.Matches(caseId))
        {
            return cached.ToObservation();
        }

        var computed = await compute().ConfigureAwait(false);
        if (cachePath != null)
        {
            await TryWriteAsync(cachePath, CachedObservation.FromObservation(computed), cancellationToken).ConfigureAwait(false);
        }

        return computed;
    }

    private static async Task<ImmutableArray<CorpusObservation>> LoadOrComputeOpenSourceAsync(
        string key,
        OpenSourceCorpusDocument document,
        Func<Task<ImmutableArray<CorpusObservation>>> compute,
        CancellationToken cancellationToken)
    {
        var cachePath = GetDiskCachePath("oss", key);
        if (cachePath != null && await TryReadAsync<ImmutableArray<CachedObservation>>(cachePath, cancellationToken).ConfigureAwait(false) is { IsDefault: false } cached &&
            cached.Length == document.Methods.Length &&
            !cached.Where((entry, index) => entry == null || !entry.Matches(document.Methods[index].Id + ".baseline")).Any())
        {
            return [.. cached.Select(static entry => entry.ToObservation())];
        }

        var computed = await compute().ConfigureAwait(false);
        if (cachePath != null)
        {
            await TryWriteAsync(
                cachePath,
                computed.Select(CachedObservation.FromObservation).ToImmutableArray(),
                cancellationToken).ConfigureAwait(false);
        }

        return computed;
    }

    private static string? GetDiskCachePath(string prefix, string key)
    {
        var directory = Environment.GetEnvironmentVariable(CacheDirectoryEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var diskKey = ComputeSha256(CacheSchemaVersion + "\0" + BinaryIdentity.Value + "\0" + prefix + "\0" + key);
        return Path.Combine(Path.GetFullPath(directory), $"{prefix}-{diskKey}.json");
    }

    private static async Task<T?> TryReadAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return default;
        }
    }

    private static async Task TryWriteAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            await File.WriteAllTextAsync(temporary, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (IOException)
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static string ComputeSyntheticKey(CorpusCase item)
    {
        return ComputeSha256(string.Concat(
            CacheSchemaVersion,
            "\0synthetic\0",
            item.Id,
            "\0",
            item.Mode,
            "\0",
            item.Source));
    }

    private static string ComputeOpenSourceKey(OpenSourceCorpusDocument document)
    {
        var sourceId = document.Files.Select(static file => file.SourceId)
            .Concat(document.Methods.Select(static method => method.SourceId))
            .Distinct(StringComparer.Ordinal)
            .SingleOrDefault() ?? string.Empty;
        var options = OpenSourceCorpusCatalog.GetCompilationOptions(document, sourceId);
        var pinned = !document.Sources.IsDefault &&
            document.Sources.Any(source => source is not null && string.Equals(source.Id, sourceId, StringComparison.Ordinal));
        var builder = new StringBuilder();
        builder.Append(CacheSchemaVersion).Append("\0oss\0")
            .Append(sourceId).Append('\0')
            .Append(pinned ? '1' : '0').Append('\0')
            .Append(options.Nullable ? '1' : '0')
            .Append(options.CheckOverflow ? '1' : '0')
            .Append(options.AllowUnsafe ? '1' : '0').Append('\0');
        if (!options.GlobalUsings.IsDefault)
        {
            foreach (var name in options.GlobalUsings)
            {
                builder.Append(name).Append(';');
            }
        }
        builder.Append('\0');
        if (!options.PreprocessorSymbols.IsDefault)
        {
            foreach (var symbol in options.PreprocessorSymbols)
            {
                builder.Append(symbol).Append(';');
            }
        }
        builder.Append('\0');
        foreach (var file in document.Files)
        {
            builder.Append(file.SourceId).Append('|')
                .Append(file.Path).Append('|')
                .Append(OpenSourceCorpusCatalog.ComputeNormalizedSha256(
                    OpenSourceCorpusCatalog.NormalizeLineEndings(file.Content)))
                .Append('\n');
        }
        builder.Append('\0');
        foreach (var method in document.Methods)
        {
            builder.Append(method.Id).Append('|')
                .Append(method.SourceId).Append('|')
                .Append(method.Path).Append('|')
                .Append(method.StartLine.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(method.EndLine.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(method.Mode).Append('\n');
        }
        return ComputeSha256(builder.ToString());
    }

    private static string ComputeBinaryIdentity()
    {
        var builder = new StringBuilder();
        var directory = Path.GetDirectoryName(typeof(CorpusGate).Assembly.Location);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                         .Where(static file =>
                         {
                             var name = Path.GetFileName(file);
                             return name.StartsWith("SharpProof.", StringComparison.Ordinal) ||
                                 string.Equals(name, "Microsoft.Z3.dll", StringComparison.Ordinal);
                         })
                         .OrderBy(static file => Path.GetFileName(file), StringComparer.Ordinal))
            {
                builder.Append(Path.GetFileName(path)).Append('=')
                    .Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
                    .Append('\n');
            }
        }
        builder.Append("libz3=").Append(ContainerContract.GetZ3LibrarySha256Required()).Append('\n');
        return ComputeSha256(builder.ToString());
    }

    private static string ComputeSha256(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private sealed class CachedObservation
    {
        public required string CaseId { get; init; }
        public required CorpusVerdict Verdict { get; init; }
        public required AnalyzerSemanticOutcome SemanticOutcome { get; init; }
        public required ImmutableArray<string> Diagnostics { get; init; }
        public required WorkerClaimOutcome? NativeOutcome { get; init; }

        public bool Matches(string expectedId)
        {
            ArgumentNullException.ThrowIfNull(expectedId);
            return string.Equals(CaseId, expectedId, StringComparison.Ordinal) &&
                !Diagnostics.IsDefault && Diagnostics.All(static message => message != null);
        }

        public static CachedObservation FromObservation(CorpusObservation observation)
        {
            ArgumentNullException.ThrowIfNull(observation);
            return new CachedObservation
            {
                CaseId = observation.CaseId,
                Verdict = observation.Verdict,
                SemanticOutcome = observation.SemanticOutcome,
                Diagnostics = observation.Diagnostics.IsDefault ? [] : observation.Diagnostics,
                NativeOutcome = observation.NativeOutcome
            };
        }

        public CorpusObservation ToObservation()
        {
            return new CorpusObservation(
                CaseId,
                Verdict,
                SemanticOutcome,
                Diagnostics.IsDefault ? [] : Diagnostics)
            {
                NativeOutcome = NativeOutcome
            };
        }
    }
}
