using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace SharpProof.Worker.Test.LongFuzz;

// Long-running fuzz campaigns are explicit, environment-driven NUnit tests.
// They never fail on a finding: each finding is appended to hits.jsonl,
// written as a standalone .cs file and echoed as a GitHub workflow command
// so it is visible in the live log while the campaign keeps going.
//
//   SHARPPROOF_LONGFUZZ_SEED_START  first case seed (default 1)
//   SHARPPROOF_LONGFUZZ_SEED_END    exclusive last case seed (default int.MaxValue)
//   SHARPPROOF_LONGFUZZ_MINUTES     wall-clock budget for the whole test run (default 5)
//   SHARPPROOF_LONGFUZZ_OUTPUT      output directory (default artifacts/long-fuzz under
//                                   the repository root; relative paths resolve there too)
//
// Output: hits.jsonl (one JSON object per finding), hits/*.cs (one
// standalone source per finding), stats-<harness>.json (refreshed every 50
// cases) and events.log (the live progress and workflow-command lines).
internal sealed class LongFuzzSession
{
    internal const string Category = "LongFuzz";
    internal const string SeedStartVariable = "SHARPPROOF_LONGFUZZ_SEED_START";
    internal const string SeedEndVariable = "SHARPPROOF_LONGFUZZ_SEED_END";
    internal const string MinutesVariable = "SHARPPROOF_LONGFUZZ_MINUTES";
    internal const string OutputVariable = "SHARPPROOF_LONGFUZZ_OUTPUT";
    private const int StatsInterval = 50;

    private static long s_runDeadlineTicks;

    private readonly ImmutableDictionary<string, int>.Builder _counts = ImmutableDictionary.CreateBuilder<string, int>(
        StringComparer.Ordinal
    );
    private readonly ImmutableDictionary<string, int>.Builder _hitKinds = ImmutableDictionary.CreateBuilder<string, int>(
        StringComparer.Ordinal
    );
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly DateTime _deadline;
    private const int SourcesLoggedPerKind = 3;
    private int _cases;
    private int _lastSeed;

    // A harness shares the remaining run budget with the harnesses that are
    // ordered after it, so a selection of the remaining harnesses ends on time.
    private LongFuzzSession(string harness, int harnessIndex, int harnessCount)
    {
        if (harnessIndex < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(harnessIndex));
        }
        if (harnessCount < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(harnessCount));
        }

        ArgumentNullException.ThrowIfNull(harness);
        Harness = harness;
        SeedStart = ReadInt(SeedStartVariable, 1);
        SeedEnd = ReadInt(SeedEndVariable, int.MaxValue);
        Output = ResolveOutput();
        Directory.CreateDirectory(Path.Combine(Output, "hits"));
        var now = DateTime.UtcNow;
        var candidateTicks = (now + TimeSpan.FromMinutes(ReadDouble(MinutesVariable, 5))).Ticks;
        var existingTicks = Interlocked.CompareExchange(ref s_runDeadlineTicks, candidateTicks, 0);
        var runDeadline = new DateTime(existingTicks == 0 ? candidateTicks : existingTicks, DateTimeKind.Utc);
        var remaining = runDeadline > now ? runDeadline - now : TimeSpan.Zero;
        _deadline = now + (remaining / Math.Max(1, harnessCount - harnessIndex));
        _lastSeed = SeedStart - 1;
    }

    internal static async Task<LongFuzzSession> CreateAsync(string harness, int harnessIndex, int harnessCount)
    {
        var session = new LongFuzzSession(harness, harnessIndex, harnessCount);
        await session.ProgressAsync(
            "LongFuzz "
                + harness
                + ": seeds from "
                + session.SeedStart
                + " until "
                + session._deadline.ToString("u", CultureInfo.InvariantCulture)
                + ", output "
                + session.Output
        );
        return session;
    }

    internal string Harness { get; }
    internal int SeedStart { get; }
    internal int SeedEnd { get; }
    internal string Output { get; }
    internal int Cases => _cases;
    internal int Hits => _hitKinds.Values.Sum();
    internal ImmutableDictionary<string, int> Counts => _counts.ToImmutable();

    internal async IAsyncEnumerable<int> SeedsAsync()
    {
        for (var seed = SeedStart; seed < SeedEnd && DateTime.UtcNow < _deadline; seed++)
        {
            if (_cases > 0 && _cases % StatsInterval == 0)
            {
                await WriteStatsAsync();
            }
            _lastSeed = seed;
            _cases++;
            yield return seed;
        }
    }

    internal void Count(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Count(key, 1);
    }

    internal void Count(string key, int increment)
    {
        ArgumentNullException.ThrowIfNull(key);
        _counts[key] = _counts.GetValueOrDefault(key) + increment;
    }

    internal async Task RecordHitAsync(LongFuzzHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        _hitKinds[hit.Kind] = _hitKinds.GetValueOrDefault(hit.Kind) + 1;
        var stem = Harness + "-seed" + hit.Seed.ToString(CultureInfo.InvariantCulture) + "-" + hit.Kind;
        var header = new StringBuilder();
        header.Append("// LongFuzz ").Append(Harness).Append(" seed ").Append(hit.Seed).Append(" kind ").AppendLine(hit.Kind);
        header.Append("// claim: ").AppendLine(hit.Claim);
        header.Append("// worker: ").Append(hit.WorkerOutcome).Append(' ').AppendLine(hit.WorkerReason);
        header.Append("// runtime: ").AppendLine(OneLine(hit.Runtime));
        foreach (var line in hit.Details.Split('\n'))
        {
            header.Append("// ").AppendLine(line.TrimEnd('\r'));
        }
        string sourceFile;
        var suffix = 0;
        while (true)
        {
            var name = stem + (suffix == 0 ? "" : "-" + suffix.ToString(CultureInfo.InvariantCulture)) + ".cs";
            var sourcePath = Path.Combine(Output, "hits", name);
            FileStream file;
            try
            {
                file = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            }
            catch (IOException) when (File.Exists(sourcePath))
            {
                suffix++;
                continue;
            }
            await using (file)
            await using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(header.ToString());
                await writer.WriteAsync(hit.Source);
                await writer.WriteAsync('\n');
            }
            sourceFile = "hits/" + name;
            break;
        }
        var record = new LongFuzzHitRecord(
            Harness,
            hit.Kind,
            hit.Severity,
            hit.Seed,
            hit.Claim,
            hit.WorkerOutcome,
            hit.WorkerReason,
            hit.Runtime,
            hit.Details,
            sourceFile,
            hit.Source,
            DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
        );
        await File.AppendAllTextAsync(Path.Combine(Output, "hits.jsonl"), JsonSerializer.Serialize(record) + "\n");
        await ProgressAsync(
            "::"
                + hit.Severity
                + "::"
                + Escape(
                    "LongFuzz "
                        + Harness
                        + " seed "
                        + hit.Seed
                        + " "
                        + hit.Kind
                        + " ["
                        + hit.Claim
                        + "] worker="
                        + hit.WorkerOutcome
                        + " "
                        + hit.WorkerReason
                        + " runtime="
                        + OneLine(hit.Runtime)
                        + " :: "
                        + OneLine(hit.Details)
                        + " -> "
                        + sourceFile
                )
        );
        // The log alone is enough to reproduce a failure. One source per
        // harness and kind is enough there; every hit keeps its own file.
        if (hit.Severity == "error" && _hitKinds[hit.Kind] <= SourcesLoggedPerKind)
        {
            await ProgressAsync("::group::" + Escape("Source of " + sourceFile) + "\n" + header + hit.Source.TrimEnd() + "\n::endgroup::");
        }
    }

    private async Task WriteStatsAsync()
    {
        var stats = new LongFuzzStats(
            Harness,
            SeedStart,
            _lastSeed,
            _cases,
            Hits,
            Math.Round(_elapsed.Elapsed.TotalMinutes, 2),
            _hitKinds.ToImmutableSortedDictionary(StringComparer.Ordinal),
            _counts.ToImmutableSortedDictionary(StringComparer.Ordinal)
        );
        await File.WriteAllTextAsync(Path.Combine(Output, "stats-" + Harness + ".json"), JsonSerializer.Serialize(stats) + "\n");
    }

    internal async Task<string> FinishAsync()
    {
        await WriteStatsAsync();
        var summary =
            "LongFuzz "
            + Harness
            + ": "
            + _cases
            + " cases, seeds "
            + SeedStart
            + ".."
            + _lastSeed
            + ", "
            + Hits
            + " hits ("
            + string.Join(", ", _hitKinds.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))
            + ") in "
            + _elapsed.Elapsed.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture)
            + " min";
        await ProgressAsync(summary);
        return summary;
    }

    // vstest does not stream test-host output at its default verbosity, so
    // every progress line is also appended to events.log for `tail -F`.
    private async Task ProgressAsync(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        await TestContext.Progress.WriteLineAsync(line);
        await File.AppendAllTextAsync(Path.Combine(Output, "events.log"), line + "\n");
    }

    private static string OneLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var single = text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal);
        return single.Length > 600 ? single[..600] + "..." : single;
    }

    // GitHub workflow command data must stay on one line.
    private static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal)
            .Replace("\n", "%0A", StringComparison.Ordinal);
    }

    private static string ResolveOutput()
    {
        var configured = Environment.GetEnvironmentVariable(OutputVariable);
        var root = TestRepository.FindRoot();
        if (string.IsNullOrWhiteSpace(configured))
        {
            return Path.Combine(root, "artifacts", "long-fuzz");
        }
        return Path.IsPathRooted(configured) ? configured : Path.Combine(root, configured);
    }

    private static int ReadInt(string name, int fallback)
    {
        ArgumentNullException.ThrowIfNull(name);
        var text = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(text) ? fallback : int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static double ReadDouble(string name, double fallback)
    {
        ArgumentNullException.ThrowIfNull(name);
        var text = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(text) ? fallback : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}

internal sealed record LongFuzzHit(
    string Kind,
    string Severity,
    int Seed,
    string Claim,
    string WorkerOutcome,
    string WorkerReason,
    string Runtime,
    string Details,
    string Source
)
{
    internal const string Error = "error";
    internal const string Warning = "warning";
    public string Kind { get; init; } = Kind ?? throw new System.ArgumentNullException(nameof(Kind));
    public string Severity { get; init; } = Severity ?? throw new System.ArgumentNullException(nameof(Severity));
    public string Claim { get; init; } = Claim ?? throw new System.ArgumentNullException(nameof(Claim));
    public string WorkerOutcome { get; init; } = WorkerOutcome ?? throw new System.ArgumentNullException(nameof(WorkerOutcome));
    public string WorkerReason { get; init; } = WorkerReason ?? throw new System.ArgumentNullException(nameof(WorkerReason));
    public string Runtime { get; init; } = Runtime ?? throw new System.ArgumentNullException(nameof(Runtime));
    public string Details { get; init; } = Details ?? throw new System.ArgumentNullException(nameof(Details));
    public string Source { get; init; } = Source ?? throw new System.ArgumentNullException(nameof(Source));
}

internal sealed record LongFuzzHitRecord(
    string Harness,
    string Kind,
    string Severity,
    int Seed,
    string Claim,
    string WorkerOutcome,
    string WorkerReason,
    string Runtime,
    string Details,
    string SourceFile,
    string Source,
    string FoundUtc
)
{
    public string Harness { get; init; } = Harness ?? throw new System.ArgumentNullException(nameof(Harness));
    public string Kind { get; init; } = Kind ?? throw new System.ArgumentNullException(nameof(Kind));
    public string Severity { get; init; } = Severity ?? throw new System.ArgumentNullException(nameof(Severity));
    public string Claim { get; init; } = Claim ?? throw new System.ArgumentNullException(nameof(Claim));
    public string WorkerOutcome { get; init; } = WorkerOutcome ?? throw new System.ArgumentNullException(nameof(WorkerOutcome));
    public string WorkerReason { get; init; } = WorkerReason ?? throw new System.ArgumentNullException(nameof(WorkerReason));
    public string Runtime { get; init; } = Runtime ?? throw new System.ArgumentNullException(nameof(Runtime));
    public string Details { get; init; } = Details ?? throw new System.ArgumentNullException(nameof(Details));
    public string SourceFile { get; init; } = SourceFile ?? throw new System.ArgumentNullException(nameof(SourceFile));
    public string Source { get; init; } = Source ?? throw new System.ArgumentNullException(nameof(Source));
    public string FoundUtc { get; init; } = FoundUtc ?? throw new System.ArgumentNullException(nameof(FoundUtc));
}

internal sealed record LongFuzzStats(
    string Harness,
    int SeedStart,
    int LastSeed,
    int Cases,
    int Hits,
    double ElapsedMinutes,
    ImmutableSortedDictionary<string, int> HitKinds,
    ImmutableSortedDictionary<string, int> Counts
)
{
    public string Harness { get; init; } = Harness ?? throw new System.ArgumentNullException(nameof(Harness));
    public ImmutableSortedDictionary<string, int> HitKinds { get; init; } =
        HitKinds ?? throw new System.ArgumentNullException(nameof(HitKinds));
    public ImmutableSortedDictionary<string, int> Counts { get; init; } = Counts ?? throw new System.ArgumentNullException(nameof(Counts));
}
