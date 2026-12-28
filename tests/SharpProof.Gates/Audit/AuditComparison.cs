using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SharpProof.Gates.Audit;

// Compares the per-entry records of two audit reports. Entries are matched by
// repository, project, file, line, name and kind: the corpus is pinned, so these
// do not move between two commits of the analyzer. Entries that share all six
// are counted together.
internal static class AuditComparison
{
    private const int SampleLimit = 50;

    internal sealed class Result
    {
        public int Baseline { get; init; }

        public int Current { get; init; }

        public int Gained { get; init; }

        public int Lost { get; init; }

        public int Added { get; init; }

        public int Removed { get; init; }

        public ImmutableSortedDictionary<string, int> LostLabels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableArray<string> LostSamples { get; init; } = [];
    }

    private sealed class Counts
    {
        public int Baseline { get; set; }

        public int BaselineExact { get; set; }

        public int Current { get; set; }

        public int CurrentExact { get; set; }

        public string CurrentLabel { get; set; } = "(entry removed)";
    }

    // What one report holds for one key: how many entries, how many are exact, and the labels of
    // the last one that is not.
    private sealed class Tally
    {
        public int Count { get; set; }

        public int Exact { get; set; }

        public string? Label { get; set; }
    }

    private sealed class Entry
    {
        public string Repository { get; init; } = string.Empty;

        public string Project { get; init; } = string.Empty;

        public string File { get; init; } = string.Empty;

        public int Line { get; init; }

        public string Method { get; init; } = string.Empty;

        public string? Kind { get; init; }

        public bool Exact { get; init; }

        public ImmutableArray<string> Labels { get; init; } = [];
    }

    // Only the audited repositories are compared, so a run over part of the
    // corpus does not report the rest of the baseline as removed. A run of one
    // target framework per project also names the projects it audited.
    internal static Result Compare(IEnumerable<string> baseline, IEnumerable<string> current, IReadOnlySet<string> repositories,
        IReadOnlySet<(string, string)>? projects = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(repositories);
        // Parsing the lines is nearly all of the time, so the two reports are read side by side
        // and then joined by key.
        Dictionary<(string, string, string, int, string, string?), Tally>? baselineTallies = null;
        Dictionary<(string, string, string, int, string, string?), Tally>? currentTallies = null;
        Parallel.Invoke(
            () => baselineTallies = Read(baseline, repositories, projects),
            () => currentTallies = Read(current, repositories, projects));
        var entries = new Dictionary<(string, string, string, int, string, string?), Counts>(baselineTallies!.Count);
        foreach (var (key, tally) in baselineTallies)
        {
            entries.Add(key, new Counts { Baseline = tally.Count, BaselineExact = tally.Exact });
        }

        foreach (var (key, tally) in currentTallies!)
        {
            if (!entries.TryGetValue(key, out var counts))
            {
                counts = new Counts();
                entries.Add(key, counts);
            }

            counts.Current = tally.Count;
            counts.CurrentExact = tally.Exact;
            if (tally.Label != null)
            {
                counts.CurrentLabel = tally.Label;
            }
        }

        var lostLabels = new Dictionary<string, int>(StringComparer.Ordinal);
        var lostSamples = new List<string>();
        var gained = 0;
        var lost = 0;
        foreach (var (key, counts) in entries)
        {
            gained += Math.Max(0, counts.CurrentExact - counts.BaselineExact);
            var dropped = Math.Max(0, counts.BaselineExact - counts.CurrentExact);
            if (dropped == 0)
            {
                continue;
            }

            lost += dropped;
            var (repository, project, file, line, method, kind) = key;
            lostLabels[counts.CurrentLabel] = lostLabels.GetValueOrDefault(counts.CurrentLabel) + dropped;
            lostSamples.Add(string.Create(CultureInfo.InvariantCulture,
                $"{repository} / {project} / {file}:{line} {kind ?? method}: {counts.CurrentLabel}"));
        }

        return new Result
        {
            Baseline = entries.Values.Sum(static counts => counts.Baseline),
            Current = entries.Values.Sum(static counts => counts.Current),
            Gained = gained,
            Lost = lost,
            Added = entries.Values.Sum(static counts => Math.Max(0, counts.Current - counts.Baseline)),
            Removed = entries.Values.Sum(static counts => Math.Max(0, counts.Baseline - counts.Current)),
            LostLabels = lostLabels.ToImmutableSortedDictionary(StringComparer.Ordinal),
            LostSamples = [.. lostSamples.Order(StringComparer.Ordinal).Take(SampleLimit)],
        };
    }

    private static Dictionary<(string, string, string, int, string, string?), Tally> Read(
        IEnumerable<string> lines,
        IReadOnlySet<string> repositories,
        IReadOnlySet<(string, string)>? projects)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(repositories);
        var tallies = new Dictionary<(string, string, string, int, string, string?), Tally>();
        foreach (var line in lines)
        {
            var entry = JsonSerializer.Deserialize<Entry>(line)
                ?? throw new InvalidDataException("An audit report line is not an entry.");
            if (!repositories.Contains(entry.Repository) || projects != null && !projects.Contains((entry.Repository, entry.Project)))
            {
                continue;
            }

            var key = (entry.Repository, entry.Project, entry.File, entry.Line, entry.Method, entry.Kind);
            if (!tallies.TryGetValue(key, out var tally))
            {
                tally = new Tally();
                tallies.Add(key, tally);
            }

            tally.Count++;
            if (entry.Exact)
            {
                tally.Exact++;
            }
            else
            {
                tally.Label = string.Join(" ; ", entry.Labels);
            }
        }

        return tallies;
    }

    internal static string RenderMarkdown(string title, Result result)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(result);
        var text = new StringBuilder();
        _ = text.Append(CultureInfo.InvariantCulture, $"## {title}\n\n")
            .Append("| Baseline | Current | Newly exact | No longer exact | Added | Removed |\n")
            .Append("| ---: | ---: | ---: | ---: | ---: | ---: |\n")
            .Append(CultureInfo.InvariantCulture,
                $"| {result.Baseline} | {result.Current} | {result.Gained} | {result.Lost} | {result.Added} | {result.Removed} |\n\n");
        if (result.Lost == 0)
        {
            return text.ToString();
        }

        _ = text.Append("### What the lost entries report now\n\n");
        foreach (var (label, count) in result.LostLabels.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            _ = text.Append(CultureInfo.InvariantCulture, $"- {count}: {label}\n");
        }

        _ = text.Append(CultureInfo.InvariantCulture, $"\n### First {result.LostSamples.Length} lost entries\n\n");
        foreach (var sample in result.LostSamples)
        {
            _ = text.Append(CultureInfo.InvariantCulture, $"- {sample}\n");
        }

        return text.Append('\n').ToString();
    }
}
