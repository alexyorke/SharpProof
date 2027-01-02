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

internal sealed record BaselineClaimIdentity(
    string ClaimId,
    string CallableId,
    string Kind)
{
    public string ClaimId { get; init; } = ClaimId ?? throw new ArgumentNullException(nameof(ClaimId));
    public string CallableId { get; init; } = CallableId ?? throw new ArgumentNullException(nameof(CallableId));
    public string Kind { get; init; } = Kind ?? throw new ArgumentNullException(nameof(Kind));
}

internal sealed record VerificationBaseline
{
    public int SchemaVersion { get; init; }
    public string? ProtocolVersion { get; init; }
    public string? ApiSpecContentSha256 { get; init; }
    public string? AssemblyIdentity { get; init; }
    public string? TargetFramework { get; init; }
    public ImmutableArray<BaselineUnknownEntry> UnknownClaims { get; init; }
    public ImmutableArray<string> ProvenClaimIds { get; init; }
    public ImmutableArray<BaselineClaimIdentity> ProvenClaims { get; init; }
    public ImmutableArray<string> CompleteCallableIds { get; init; }
}

internal sealed record BaselineEvaluation(
    ImmutableArray<string> RefutedClaims,
    ImmutableArray<string> NewUnknownClaims,
    ImmutableArray<string> RegressedFromProvenClaims,
    ImmutableArray<string> MissingProvenClaims,
    ImmutableArray<string> MissingUnknownClaims,
    ImmutableArray<string> NewVacuousProvenClaims,
    ImmutableArray<string> NewIncompleteCallables,
    ImmutableArray<string> BaselinedUnknownClaims,
    ImmutableArray<string> ResolvedBaselineEntries)
{
    public ImmutableArray<string> RefutedClaims { get; init; } = RefutedClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(RefutedClaims)) : RefutedClaims;
    public ImmutableArray<string> NewUnknownClaims { get; init; } = NewUnknownClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(NewUnknownClaims)) : NewUnknownClaims;
    public ImmutableArray<string> RegressedFromProvenClaims { get; init; } = RegressedFromProvenClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(RegressedFromProvenClaims)) : RegressedFromProvenClaims;
    public ImmutableArray<string> MissingProvenClaims { get; init; } = MissingProvenClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(MissingProvenClaims)) : MissingProvenClaims;
    public ImmutableArray<string> MissingUnknownClaims { get; init; } = MissingUnknownClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(MissingUnknownClaims)) : MissingUnknownClaims;
    public ImmutableArray<string> NewVacuousProvenClaims { get; init; } = NewVacuousProvenClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(NewVacuousProvenClaims)) : NewVacuousProvenClaims;
    public ImmutableArray<string> NewIncompleteCallables { get; init; } = NewIncompleteCallables.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(NewIncompleteCallables)) : NewIncompleteCallables;
    public ImmutableArray<string> BaselinedUnknownClaims { get; init; } = BaselinedUnknownClaims.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(BaselinedUnknownClaims)) : BaselinedUnknownClaims;
    public ImmutableArray<string> ResolvedBaselineEntries { get; init; } = ResolvedBaselineEntries.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(ResolvedBaselineEntries)) : ResolvedBaselineEntries;

    internal bool HasRegressions =>
        RefutedClaims.Length > 0 ||
        NewUnknownClaims.Length > 0 ||
        RegressedFromProvenClaims.Length > 0 ||
        MissingProvenClaims.Length > 0 ||
        MissingUnknownClaims.Length > 0 ||
        NewVacuousProvenClaims.Length > 0 ||
        NewIncompleteCallables.Length > 0;
}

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

        var provenClaims = response.ClaimResults
            .Where(static item =>
            {
                global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                return item.Outcome == WorkerClaimOutcome.Proven;
            })
            .OrderBy(static item => item.ClaimId, StringComparer.Ordinal)
            .Select(item =>
            {
                var claim = claims[item.ClaimId];
                return new BaselineClaimIdentity(
                    claim.ClaimId,
                    claim.CallableId,
                    claim.Kind.ToString());
            })
            .ToImmutableArray();

        var proven = provenClaims
            .Select(static item => item.ClaimId)
            .ToImmutableArray();

        var completeCallables = response.CallableResults
            .Where(static item =>
            {
                global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                return item.Coverage == WorkerCallableCoverage.Complete;
            })
            .Select(static item => item.CallableId)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        return new VerificationBaseline
        {
            SchemaVersion = CurrentSchemaVersion,
            ProtocolVersion = response.ProtocolVersion,
            ApiSpecContentSha256 = response.Summary.Versions.ApiSpecContentSha256,
            AssemblyIdentity = assemblyIdentity,
            TargetFramework = targetFramework,
            UnknownClaims = unknowns,
            ProvenClaimIds = proven,
            ProvenClaims = provenClaims,
            CompleteCallableIds = completeCallables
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

        await File.WriteAllTextAsync(fullPath, Serialize(baseline) + Environment.NewLine, ToolDefaults.Utf8NoBom, cancellationToken).ConfigureAwait(false);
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

    internal static BaselineEvaluation Evaluate(
        VerificationBaseline baseline,
        WorkerVerifyResponse current,
        string? assemblyIdentity = null,
        string? targetFramework = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        if (current.RunStatus != WorkerRunStatus.Complete)
        { throw new InvalidOperationException("Cannot check a baseline against an incomplete verification run."); }

        if (baseline.ProtocolVersion != null &&
            !string.Equals(baseline.ProtocolVersion, current.ProtocolVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Baseline protocol version '{baseline.ProtocolVersion}' does not match current protocol version '{current.ProtocolVersion}'.");
        }

        if (baseline.ApiSpecContentSha256 != null &&
            !string.Equals(baseline.ApiSpecContentSha256, current.Summary.Versions.ApiSpecContentSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Baseline and current evidence use incompatible specification identities.");
        }

        if (!string.IsNullOrWhiteSpace(baseline.AssemblyIdentity) &&
            !string.IsNullOrWhiteSpace(assemblyIdentity) &&
            !string.Equals(baseline.AssemblyIdentity, assemblyIdentity, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Baseline assembly identity '{baseline.AssemblyIdentity}' does not match current assembly identity '{assemblyIdentity}'.");
        }

        if (!string.IsNullOrWhiteSpace(baseline.TargetFramework) &&
            !string.IsNullOrWhiteSpace(targetFramework) &&
            !string.Equals(baseline.TargetFramework, targetFramework, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Baseline target framework '{baseline.TargetFramework}' does not match current target framework '{targetFramework}'.");
        }

        var currentClaims = current.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);

        foreach (var entry in baseline.UnknownClaims)
        {
            if (currentClaims.TryGetValue(entry.ClaimId, out var currentClaim) &&
                (!string.Equals(currentClaim.CallableId, entry.CallableId, StringComparison.Ordinal) ||
                 !string.Equals(currentClaim.Kind.ToString(), entry.Kind, StringComparison.Ordinal)))
            {
                throw new InvalidDataException("The same claim identifier refers to different callable or contract identities.");
            }
        }

        if (!baseline.ProvenClaims.IsDefault)
        {
            foreach (var entry in baseline.ProvenClaims)
            {
                if (currentClaims.TryGetValue(entry.ClaimId, out var currentClaim) &&
                    (!string.Equals(currentClaim.CallableId, entry.CallableId, StringComparison.Ordinal) ||
                     !string.Equals(currentClaim.Kind.ToString(), entry.Kind, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException("The same claim identifier refers to different callable or contract identities.");
                }
            }
        }

        var baselinedUnknownIds = baseline.UnknownClaims
            .Select(static entry => entry.ClaimId)
            .ToHashSet(StringComparer.Ordinal);
        var baselineProvenIds = baseline.ProvenClaimIds.ToHashSet(StringComparer.Ordinal);

        var refuted = ImmutableArray.CreateBuilder<string>();
        var newUnknown = ImmutableArray.CreateBuilder<string>();
        var regressedFromProven = ImmutableArray.CreateBuilder<string>();
        var newVacuousProven = ImmutableArray.CreateBuilder<string>();
        var baselinedUnknown = ImmutableArray.CreateBuilder<string>();
        var presentIds = new HashSet<string>(StringComparer.Ordinal);
        var provenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var result in current.ClaimResults.OrderBy(static item =>
        {
            global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
            return item.ClaimId;
        }, StringComparer.Ordinal))
        {
            presentIds.Add(result.ClaimId);
            switch (result.Outcome)
            {
                case WorkerClaimOutcome.Proven:
                    provenIds.Add(result.ClaimId);
                    if (baselineProvenIds.Contains(result.ClaimId) && result.Vacuity != WorkerVacuityKind.None)
                    {
                        newVacuousProven.Add(result.ClaimId);
                    }
                    break;
                case WorkerClaimOutcome.Refuted:
                    refuted.Add(result.ClaimId);
                    break;
                case WorkerClaimOutcome.Unknown:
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

        var missingProven = baselineProvenIds
            .Where(id => !presentIds.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        var missingUnknown = baselinedUnknownIds
            .Where(id => !presentIds.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        var resolved = baselinedUnknownIds
            .Where(id => provenIds.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        var newIncomplete = baseline.CompleteCallableIds.IsDefault
            ? ImmutableArray<string>.Empty
            : current.CallableResults
                .Where(item =>
                {
                    global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
                    return item.Coverage == WorkerCallableCoverage.Incomplete &&
                        baseline.CompleteCallableIds.Contains(item.CallableId, StringComparer.Ordinal);
                })
                .Select(static item => item.CallableId)
                .Order(StringComparer.Ordinal)
                .ToImmutableArray();

        return new BaselineEvaluation(
            refuted.ToImmutable(),
            newUnknown.ToImmutable(),
            regressedFromProven.ToImmutable(),
            missingProven,
            missingUnknown,
            newVacuousProven.ToImmutable(),
            newIncomplete,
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
        foreach (var id in evaluation.MissingProvenClaims)
        {
            writer.WriteLine("MISSING PROVEN " + id);
        }
        foreach (var id in evaluation.MissingUnknownClaims)
        {
            writer.WriteLine("MISSING BASELINE UNKNOWN " + id);
        }
        foreach (var id in evaluation.NewVacuousProvenClaims)
        {
            writer.WriteLine("VACUOUS PROVEN " + id);
        }
        foreach (var id in evaluation.NewIncompleteCallables)
        {
            writer.WriteLine("INCOMPLETE CALLABLE " + id);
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
            $"Baseline ratchet: {evaluation.RefutedClaims.Length} refuted, {evaluation.NewUnknownClaims.Length} new unknown, {evaluation.RegressedFromProvenClaims.Length} proven->unknown regressions, {evaluation.MissingProvenClaims.Length} missing proven, {evaluation.MissingUnknownClaims.Length} missing baseline unknown, {evaluation.NewVacuousProvenClaims.Length} vacuous proven, {evaluation.NewIncompleteCallables.Length} new incomplete callables, {evaluation.BaselinedUnknownClaims.Length} baselined unknown, {evaluation.ResolvedBaselineEntries.Length} resolved baseline entries."));
    }
}
