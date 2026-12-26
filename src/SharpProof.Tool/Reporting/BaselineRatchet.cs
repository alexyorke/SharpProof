using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal sealed record BaselineUnknownEntry(
    string ClaimId,
    string CallableId,
    string Kind,
    string Reason,
    string Path)
{
    public string ClaimId { get; init; } = ClaimId ?? throw new ArgumentNullException(nameof(ClaimId));
    public string CallableId { get; init; } = CallableId ?? throw new ArgumentNullException(nameof(CallableId));
    public string Kind { get; init; } = Kind ?? throw new ArgumentNullException(nameof(Kind));
    public string Reason { get; init; } = Reason ?? throw new ArgumentNullException(nameof(Reason));
    public string Path { get; init; } = Path ?? throw new ArgumentNullException(nameof(Path));
}

internal sealed record VerificationBaseline
{
    public int SchemaVersion { get; init; }
    public string? AssemblyIdentity { get; init; }
    public string? TargetFramework { get; init; }
    public ImmutableArray<BaselineUnknownEntry> UnknownClaims { get; init; }
    public ImmutableArray<string> ProvenClaimIds { get; init; }
}

internal sealed record BaselineEvaluation(
    ImmutableArray<string> RefutedClaims,
    ImmutableArray<string> NewUnknownClaims,
    ImmutableArray<string> RegressedFromProvenClaims,
    ImmutableArray<string> BaselinedUnknownClaims,
    ImmutableArray<string> ResolvedBaselineEntries)
{
    public ImmutableArray<string> RefutedClaims { get; init; } = RefutedClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(RefutedClaims)) : RefutedClaims;
    public ImmutableArray<string> NewUnknownClaims { get; init; } = NewUnknownClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(NewUnknownClaims)) : NewUnknownClaims;
    public ImmutableArray<string> RegressedFromProvenClaims { get; init; } = RegressedFromProvenClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(RegressedFromProvenClaims)) : RegressedFromProvenClaims;
    public ImmutableArray<string> BaselinedUnknownClaims { get; init; } = BaselinedUnknownClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(BaselinedUnknownClaims)) : BaselinedUnknownClaims;
    public ImmutableArray<string> ResolvedBaselineEntries { get; init; } = ResolvedBaselineEntries.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(ResolvedBaselineEntries)) : ResolvedBaselineEntries;

    internal bool HasRegressions =>
        RefutedClaims.Length > 0 ||
        NewUnknownClaims.Length > 0 ||
        RegressedFromProvenClaims.Length > 0;
}

// Snapshots existing Unknown claims for incremental adoption so brownfield
// repositories can enforce a strict ratchet: Refuted claims, newly introduced
// Unknown claims, and Proven->Unknown regressions fail, while baselined legacy
// Unknowns pass and resolved baseline entries are reported for cleanup.
internal static class BaselineRatchet
{
    internal const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static VerificationBaseline Create(
        WorkerVerifyResponse response,
        string? assemblyIdentity = null,
        string? targetFramework = null)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.RunStatus != WorkerRunStatus.Complete)
        { throw new InvalidOperationException("Cannot write a baseline from an incomplete verification run."); }

        var refuted = response.ClaimResults.Where(static item =>
        {
            global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
            return item.Outcome == WorkerClaimOutcome.Refuted;
        }).ToArray();
        if (refuted.Length > 0)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"Cannot write a baseline while {refuted.Length} claim(s) are Refuted. Fix refuted contracts first."));
        }

        var claims = response.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);

        var unknowns = response.ClaimResults
            .Where(static item =>
            {
                global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                return item.Outcome == WorkerClaimOutcome.Unknown;
            })
            .OrderBy(static item => item.ClaimId, StringComparer.Ordinal)
            .Select(item =>
            {
                var claim = claims[item.ClaimId];
                return new BaselineUnknownEntry(
                    claim.ClaimId,
                    claim.CallableId,
                    claim.Kind.ToString(),
                    item.Reason.ToString(),
                    claim.Location.Path.Replace('\\', '/'));
            })
            .ToImmutableArray();

        var proven = response.ClaimResults
            .Where(static item =>
            {
                global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                return item.Outcome == WorkerClaimOutcome.Proven;
            })
            .Select(static item => item.ClaimId)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        return new VerificationBaseline
        {
            SchemaVersion = CurrentSchemaVersion,
            AssemblyIdentity = assemblyIdentity,
            TargetFramework = targetFramework,
            UnknownClaims = unknowns,
            ProvenClaimIds = proven
        };
    }

    internal static string Serialize(VerificationBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        return JsonSerializer.Serialize(baseline, SerializerOptions);
    }

    internal static VerificationBaseline Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var baseline = JsonSerializer.Deserialize<VerificationBaseline>(json, SerializerOptions)
            ?? throw new InvalidDataException("The SharpProof baseline file is empty.");
        if (baseline.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"Unsupported SharpProof baseline schema version {baseline.SchemaVersion}; expected {CurrentSchemaVersion}."));
        }

        if (baseline.UnknownClaims.IsDefault || baseline.ProvenClaimIds.IsDefault)
        {
            throw new InvalidDataException("The SharpProof baseline file is missing required claim lists.");
        }

        return baseline;
    }

    internal static async Task WriteAsync(
        VerificationBaseline baseline,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(fullPath, Serialize(baseline) + Environment.NewLine, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<VerificationBaseline> ReadAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The SharpProof baseline file was not found.", fullPath);
        }

        var json = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        return Deserialize(json);
    }

    internal static BaselineEvaluation Evaluate(VerificationBaseline baseline, WorkerVerifyResponse current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        if (current.RunStatus != WorkerRunStatus.Complete)
        { throw new InvalidOperationException("Cannot check a baseline against an incomplete verification run."); }

        var baselinedUnknownIds = baseline.UnknownClaims
            .Select(static entry => entry.ClaimId)
            .ToHashSet(StringComparer.Ordinal);
        var baselineProvenIds = baseline.ProvenClaimIds.ToHashSet(StringComparer.Ordinal);

        var refuted = ImmutableArray.CreateBuilder<string>();
        var newUnknown = ImmutableArray.CreateBuilder<string>();
        var regressedFromProven = ImmutableArray.CreateBuilder<string>();
        var baselinedUnknown = ImmutableArray.CreateBuilder<string>();
        var unresolvedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var result in current.ClaimResults.OrderBy(static item =>
        {
            global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
            return item.ClaimId;
        }, StringComparer.Ordinal))
        {
            switch (result.Outcome)
            {
                case WorkerClaimOutcome.Refuted:
                    refuted.Add(result.ClaimId);
                    unresolvedIds.Add(result.ClaimId);
                    break;
                case WorkerClaimOutcome.Unknown:
                    unresolvedIds.Add(result.ClaimId);
                    if (baselineProvenIds.Contains(result.ClaimId))
                    {
                        regressedFromProven.Add(result.ClaimId);
                    }
                    else if (baselinedUnknownIds.Contains(result.ClaimId))
                    {
                        baselinedUnknown.Add(result.ClaimId);
                    }
                    else
                    {
                        newUnknown.Add(result.ClaimId);
                    }
                    break;
            }
        }

        var resolved = baseline.UnknownClaims
            .Select(static entry => entry.ClaimId)
            .Where(id => !unresolvedIds.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        return new BaselineEvaluation(
            refuted.ToImmutable(),
            newUnknown.ToImmutable(),
            regressedFromProven.ToImmutable(),
            baselinedUnknown.ToImmutable(),
            resolved);
    }

    internal static void WriteSummary(TextWriter writer, BaselineEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(evaluation);

        foreach (var id in evaluation.RefutedClaims)
        {
            writer.WriteLine("REFUTED " + id);
        }
        foreach (var id in evaluation.RegressedFromProvenClaims)
        {
            writer.WriteLine("REGRESSED PROVEN->UNKNOWN " + id);
        }
        foreach (var id in evaluation.NewUnknownClaims)
        {
            writer.WriteLine("NEW UNKNOWN " + id);
        }
        foreach (var id in evaluation.ResolvedBaselineEntries)
        {
            writer.WriteLine("RESOLVED BASELINE " + id);
        }

        writer.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Baseline ratchet: {evaluation.RefutedClaims.Length} refuted, {evaluation.NewUnknownClaims.Length} new unknown, {evaluation.RegressedFromProvenClaims.Length} proven->unknown regressions, {evaluation.BaselinedUnknownClaims.Length} baselined unknown, {evaluation.ResolvedBaselineEntries.Length} resolved/stale baseline entries."));
    }
}
