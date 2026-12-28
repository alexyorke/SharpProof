using System.Collections.Immutable;
using System.Text;
using SharpProof.Analyzer;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates;

internal static class CorpusSnapshotFormat
{
    private static readonly ImmutableArray<string> Header =
    [
        "# SharpProof analyzer corpus snapshot schema 3",
        "# case-id|verdict|semantic-outcome|sorted-diagnostics",
        "# diagnostic=id@effective-severity@normalized-location@base64-invariant-message"
    ];

    internal static string Render(IEnumerable<string> dataLines)
    {
        System.ArgumentNullException.ThrowIfNull(dataLines);
        var lines = dataLines.ToImmutableArray();
        ValidateCanonicalData(lines);
        return string.Join("\n", Header.Concat(lines)) + "\n";
    }

    internal static async Task<ImmutableArray<string>> ReadDataLinesAsync(string path, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return ParseDocument(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)).DataLines;
    }

    internal static async Task<ImmutableArray<CorpusObservation>> ReadObservationsAsync(
        string path, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return ParseDocument(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)).Observations;
    }

    internal static ImmutableArray<string> Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return ParseDocument(bytes).DataLines;
    }

    private static ParsedSnapshot ParseDocument(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || (bytes.Length >= 3 && bytes[0] == 0xEF &&
                bytes[1] == 0xBB && bytes[2] == 0xBF))
        {
            throw Invalid();
        }
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] == (byte)'\r')
            {
                throw Invalid();
            }
        }
        if (bytes[^1] != (byte)'\n' ||
            (bytes.Length > 1 && bytes[^2] == (byte)'\n'))
        {
            throw Invalid();
        }
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Corpus snapshot must be strict UTF-8.", exception);
        }
        var lines = text.Substring(0, text.Length - 1).Split('\n').ToImmutableArray();
        if (lines.Length < Header.Length)
        {
            throw Invalid();
        }
        for (var index = 0; index < Header.Length; index++)
        {
            if (!string.Equals(lines[index], Header[index], StringComparison.Ordinal))
            {
                throw Invalid();
            }
        }
        var data = lines.Skip(Header.Length).ToImmutableArray();
        return new ParsedSnapshot(data, ParseCanonicalData(data));
    }

    private static void ValidateCanonicalData(ImmutableArray<string> lines)
    {
        if (lines.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(lines));
        }
        _ = ParseCanonicalData(lines);
    }

    // Both callers materialize the array or validate initialization before parsing.
    private static ImmutableArray<CorpusObservation> ParseCanonicalData(
        ImmutableArray<string> lines)
    {
        var observations = ImmutableArray.CreateBuilder<CorpusObservation>(
            lines.Length);
        string? previousCanonical = null;
        for (var index = 0; index < lines.Length; index++)
        {
            if (!TryParseData(lines[index], out var observation) ||
                previousCanonical != null &&
                StringComparer.Ordinal.Compare(
                    previousCanonical,
                    lines[index]) > 0)
            {
                throw Invalid();
            }

            var canonical = observation.ToCanonicalLine();
            if (!string.Equals(
                    lines[index],
                    canonical,
                    StringComparison.Ordinal))
            {
                throw Invalid();
            }

            observations.Add(observation);
            previousCanonical = canonical;
        }

        return observations.ToImmutable();
    }

    internal static bool TryParseData(
        string? line,
        out CorpusObservation expectation)
    {
        expectation = null!;
        if (string.IsNullOrEmpty(line) || line[0] == '#')
        {
            return false;
        }

        var parts = line!.Split('|').ToImmutableArray();
        if (parts.Length != 4 ||
            !Enum.TryParse<CorpusVerdict>(
                parts[1],
                ignoreCase: false,
                out var verdict) ||
            !Enum.IsDefined(verdict) ||
            !Enum.TryParse<AnalyzerSemanticOutcome>(
                parts[2],
                ignoreCase: false,
                out var semanticOutcome) ||
            !Enum.IsDefined(semanticOutcome))
        {
            return false;
        }

        ImmutableArray<string> diagnostics = parts[3].Length == 0
            ? []
            : [.. parts[3].Split(',')
                .OrderBy(static diagnostic =>
                    diagnostic,
                    StringComparer.Ordinal)
            ];
        expectation = new CorpusObservation(
            parts[0],
            verdict,
            semanticOutcome,
            diagnostics);
        return true;
    }

    private static InvalidDataException Invalid()
    {
        return new InvalidDataException(
            "Corpus snapshot does not use the canonical schema-3 byte format.");
    }

    private sealed record ParsedSnapshot(
        ImmutableArray<string> DataLines,
        ImmutableArray<CorpusObservation> Observations)
    {
        public ImmutableArray<string> DataLines { get; init; } = DataLines.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(DataLines)) : DataLines;
        public ImmutableArray<CorpusObservation> Observations { get; init; } = Observations.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Observations)) : Observations;
    }
}
