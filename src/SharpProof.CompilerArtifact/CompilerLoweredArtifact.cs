using SharpProof.Ir;
using System.Collections.Immutable;
using SharpProof.Worker.Protocol;

namespace SharpProof.CompilerArtifact;

// The callable payload is the admission reason, the compiler's effect claims
// and the Total programs; the worker verifies only those programs.
internal static partial class CompilerLoweredArtifact
{
    internal static CompilerCallableArtifact Encode(CompilerCallablePreparation preparation)
    {
        preparation = RepositoryParameterGuard.NotNull(preparation, nameof(preparation));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(SharpProof.Ir.AnalysisDefaults.OperationTimeoutMinutes));
        return Encode(preparation, cancellation.Token);
    }

    internal static CompilerCallableArtifact Encode(
        CompilerCallablePreparation preparation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        preparation = ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        var resource = EncodeResource(preparation, cancellationToken);
        return new CompilerCallableArtifact
        {
            Presentation = preparation.Presentation,
            Diagnostic = preparation.Diagnostic,
            CallableId = preparation.Entry.CallableId,
            FailureReason = preparation.FailureReason,
            EffectClaims = preparation.EffectClaims,
            ResourceProgram = resource.Program,
            ResourceUnknownReason = resource.Unknown,
            ForkJoinProjection = preparation.ForkJoinProjection is { } forkJoin
                ? CompilerForkJoinProjectionCodec.Encode(forkJoin, preparation.TotalEntry ?? throw new InvalidDataException("Fork-join root entry is missing."), cancellationToken) : null,
            Total = preparation.CachedEncodedTotal is { } cachedTotal && ReferenceEquals(cachedTotal.Source, preparation.Total)
                ? cachedTotal.Artifact
                : CompilerTotalCallableArtifactCodec.Encode(preparation.Total, cancellationToken),
            TotalEntry = preparation.CachedEncodedTotalEntry is { } cachedEntry && ReferenceEquals(cachedEntry.Source, preparation.TotalEntry)
                ? cachedEntry.Artifact
                : CompilerTotalCallableArtifactCodec.EncodeEntry(preparation.TotalEntry, cancellationToken)
        };
    }

    // A program the artifact encoder would leave out (see
    // CompilerTotalCallableArtifactCodec.SupportedTermEvidence) is dropped
    // before claims are attached to it, so no call-precondition claim or
    // fork-join projection depends on a program the worker never receives.
    internal static CompilerCallablePreparation WithoutUnreadablePrograms(CompilerCallablePreparation preparation,
        CancellationToken cancellationToken)
    {
        preparation = ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        if (preparation.Total != null)
        {
            var encodedTotal = CompilerTotalCallableArtifactCodec.Encode(preparation.Total, cancellationToken);
            preparation = encodedTotal == null
                ? preparation with { Total = null, CachedEncodedTotal = null }
                : preparation with { CachedEncodedTotal = (preparation.Total, encodedTotal) };
        }
        if (preparation.TotalEntry != null)
        {
            var encodedEntry = CompilerTotalCallableArtifactCodec.EncodeEntry(preparation.TotalEntry, cancellationToken);
            preparation = encodedEntry == null
                ? preparation with { TotalEntry = null, ForkJoinProjection = null, CachedEncodedTotalEntry = null }
                : preparation with { CachedEncodedTotalEntry = (preparation.TotalEntry, encodedEntry) };
        }
        return preparation;
    }

    internal static ImmutableArray<CompilerCallablePreparation> Decode(
        ImmutableArray<CompilerCallableArtifact> artifacts,
        WorkerClaimManifest manifest,
        CompilerCompilationSnapshot compilation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        manifest = ArgumentNullGuard.NotNull(manifest, nameof(manifest));
        if (artifacts.IsDefault)
        {
            throw new InvalidDataException("The lowered callable payload is missing.");
        }

        if (compilation == null)
        {
            throw new InvalidDataException("The compiler compilation evidence is missing.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var callables = ImmutableDictionaryCapture.Create(manifest.Callables,
            static item => item.CallableId,
            static item => item ?? throw new System.ArgumentNullException(nameof(item)), StringComparer.Ordinal);
        var claims = ImmutableDictionaryCapture.Create(manifest.Claims.GroupBy(static item => item.CallableId),
            static group => group.Key,
                static group => group.OrderBy(static item => item is null ? throw new System.ArgumentNullException(nameof(item)) : (item.Ordinal)).ToImmutableArray(),
                StringComparer.Ordinal);
        if (artifacts.Length != callables.Count)
        {
            throw new InvalidDataException("The lowered callable payload does not equal the manifest.");
        }
        var callableIds = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var artifact in artifacts)
        {
            if (artifact == null ||
                artifact.CallableId == null ||
                !callableIds.Add(artifact.CallableId) ||
                !callables.ContainsKey(artifact.CallableId))
            {
                throw new InvalidDataException("The lowered callable payload does not equal the manifest.");
            }
        }

        var ordered = artifacts.OrderBy(static item => item.CallableId, StringComparer.Ordinal).ToImmutableArray();
        var targetsByIndex = new (WorkerCallableManifestEntry Entry, ImmutableArray<WorkerClaimManifestEntry> Claims)[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifact = ordered[index];
            var entry = callables[artifact.CallableId];
            var targetClaims = claims.TryGetValue(artifact.CallableId, out var rows) ? rows : [];
            if (!entry.ClaimIds.SequenceEqual(targetClaims.Select(static item => item.ClaimId), StringComparer.Ordinal))
            {
                throw new InvalidDataException("A lowered callable claim list does not equal the manifest.");
            }
            targetsByIndex[index] = (entry, targetClaims);
        }

        var decoded = new CompilerCallablePreparation[ordered.Length];
        if (ordered.Length >= 8)
        {
            var errors = new System.Runtime.ExceptionServices.ExceptionDispatchInfo?[ordered.Length];
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(ordered.Length, Math.Min(8, Math.Max(1, Environment.ProcessorCount))),
                CancellationToken = cancellationToken
            };
            Parallel.For(0, ordered.Length, parallelOptions, index =>
            {
                try
                {
                    var (entry, targetClaims) = targetsByIndex[index];
                    decoded[index] = Decode(ordered[index], entry, targetClaims, compilation, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    errors[index] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
                }
            });
            for (var index = 0; index < errors.Length; index++)
            {
                errors[index]?.Throw();
            }
        }
        else
        {
            for (var index = 0; index < ordered.Length; index++)
            {
                var (entry, targetClaims) = targetsByIndex[index];
                decoded[index] = Decode(ordered[index], entry, targetClaims, compilation, cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return [.. decoded];
    }
    private static CompilerCallablePreparation Decode(
        CompilerCallableArtifact artifact,
        WorkerCallableManifestEntry entry,
        ImmutableArray<WorkerClaimManifestEntry> claims,
        CompilerCompilationSnapshot compilation,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(claims.IsDefault, nameof(claims), "Array must be initialized.");
        cancellationToken.ThrowIfCancellationRequested();
        if (artifact.FailureReason !=
                CompilerCallableArtifactReasonCatalog.SuccessReason &&
            !CompilerCallableArtifactReasonCatalog.IsFailureReason(
                artifact.FailureReason))
        {
            throw new InvalidDataException("A lowered callable reason is invalid.");
        }

        // A metadata clause must name a module whose hash this compilation
        // recorded; an exported clause must also name an export it recorded.
        var total = CompilerTotalCallableArtifactCodec.Decode(artifact.Total, entry, claims, cancellationToken, compilation.References,
            compilation.ContractExports.IsDefault ? [] : compilation.ContractExports);
        if (total == null && claims.Any(static claim => claim.Kind == WorkerClaimKind.CallPrecondition))
        { throw new InvalidDataException("A call-precondition claim has no Total program."); }
        var resource = DecodeResource(artifact, entry, claims, total, cancellationToken);
        var totalEntry = CompilerTotalCallableArtifactCodec.DecodeEntry(artifact.TotalEntry, entry, cancellationToken);
        CompilerForkJoinProjection? forkJoin = null;
        if (artifact.ForkJoinProjection is { } payload)
        {
            if (total != null || totalEntry == null || !claims.Any(static claim => claim.EffectContractKind == WorkerEffectContractKind.ResourceUpperBound))
            { throw new InvalidDataException("Fork-join projection has no owning resource entry."); }
            forkJoin = CompilerForkJoinProjectionCodec.Decode(payload, totalEntry, cancellationToken);
        }
        return new CompilerCallablePreparation(entry, artifact.FailureReason)
        {
            Presentation = WorkerProtocolJson.IsPresentationValid(artifact.Presentation) ? artifact.Presentation :
                throw new InvalidDataException("Invalid callable presentation metadata."),
            Diagnostic = WorkerProtocolJson.IsDiagnosticContextValid(artifact.Diagnostic) ? artifact.Diagnostic :
                throw new InvalidDataException("Invalid callable diagnostic metadata."),
            EffectClaims = DecodeEffects(artifact, claims, cancellationToken),
            Compilation = compilation,
            Total = total,
            ResourceProgram = resource.Program,
            ResourceUnknownReason = resource.Unknown,
            ForkJoinProjection = forkJoin,
            TotalEntry = totalEntry
        };
    }

    private static ImmutableArray<CompilerEffectClaimArtifact> DecodeEffects(
        CompilerCallableArtifact artifact,
        ImmutableArray<WorkerClaimManifestEntry> claims,
        CancellationToken cancellationToken)
    {

        RepositoryParameterGuard.RequireInitialized(claims.IsDefault, nameof(claims), "Array must be initialized.");
        cancellationToken.ThrowIfCancellationRequested();
        if (artifact.EffectClaims.IsDefault)
        {
            throw new InvalidDataException("Compiler effect-claim evidence is missing.");
        }

        var expected = claims.Where(static item => item.Kind == WorkerClaimKind.Effect).ToImmutableArray();
        if (artifact.EffectClaims.Length != expected.Length)
        {
            throw new InvalidDataException("Compiler effect-claim evidence does not equal the manifest.");
        }

        var effectClaimIds = ImmutableHashSet.CreateBuilder<string?>(StringComparer.Ordinal);
        for (var index = 0; index < artifact.EffectClaims.Length; index++)
        {
            if (!effectClaimIds.Add(artifact.EffectClaims[index]?.ClaimId))
            {
                throw new InvalidDataException(
                    "Compiler effect-claim evidence does not equal the manifest.");
            }
        }

        for (var index = 0; index < expected.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evidence = artifact.EffectClaims[index];
            CompilerEffectClaimArtifactCodec.Validate(evidence);
            if (evidence.ClaimId != expected[index].ClaimId || evidence.ContractKind != expected[index].EffectContractKind ||
                !WorkerProtocolMetadata.ResourceConstraintsEqual(evidence.Constraint.ResourceUpperBound, expected[index].ResourceUpperBound))
            {
                throw new InvalidDataException("Compiler effect-claim evidence does not equal the manifest.");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return [.. artifact.EffectClaims];
    }
}
