using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Host;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Corpus;

internal sealed record NativeEffectOracleRow(string MethodId, string CallableId,
    WorkerClaimOutcome NativeOutcome, WorkerClaimReason NativeReason,
    bool HasTotalBody, bool HasBodyAbstraction, string? ExceptionKind, string RuntimeOracle)
{
    public string AllocationIlOracle { get; init; } = "NotRun";
    public int RuntimeChecks { get; init; }
    public long? AllocatedBytes { get; init; }
    public string MethodId { get; init; } = MethodId ?? throw new System.ArgumentNullException(nameof(MethodId));
    public string CallableId { get; init; } = CallableId ?? throw new System.ArgumentNullException(nameof(CallableId));
    public string RuntimeOracle { get; init; } = RuntimeOracle ?? throw new System.ArgumentNullException(nameof(RuntimeOracle));
}

internal sealed record NativeEffectOracleReport(string UniverseSha256, int UniverseMethodCount,
    int CheckedMethodCount, bool Exhaustive, int NativeProven, int NativeRefuted,
    int RuntimeWitnesses, int RuntimeContradictions, double WallSeconds,
    ImmutableArray<NativeEffectOracleRow> Rows,
    ImmutableDictionary<string, int> NativeUnknownReasons, bool Passed)
{
    public string ContractKind { get; init; } = "DoesNotThrow";
    public int ReachableSourceBodyCount { get; init; }
    public int ReachableSourceMayDivergeCount { get; init; }
    public int ReachableSourceUnknownEffectCount { get; init; }
    public string UniverseSha256 { get; init; } = UniverseSha256 ?? throw new System.ArgumentNullException(nameof(UniverseSha256));
    public ImmutableDictionary<string, int> NativeUnknownReasons { get; init; } = NativeUnknownReasons ?? throw new System.ArgumentNullException(nameof(NativeUnknownReasons));
    public ImmutableArray<NativeEffectOracleRow> Rows { get; init; } = Rows.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Rows)) : Rows;
}

internal static class NativeEffectOracleGate
{
    private const int WholeSourceBatchSize = 100;

    internal static Task<NativeEffectOracleReport> RunAsync(string root, CancellationToken cancellationToken, int maximumMethods = 0,
        bool allocations = false, bool purity = false, bool capabilities = false, bool summary = false, string? wholeSource = null)
    {
        return RunAsync(root, preloadedDocument: null, cancellationToken, maximumMethods, allocations, purity, capabilities, summary, wholeSource);
    }

    internal static async Task<NativeEffectOracleReport> RunAsync(string root, OpenSourceCorpusDocument? preloadedDocument,
        CancellationToken cancellationToken, int maximumMethods = 0,
        bool allocations = false, bool purity = false, bool capabilities = false, bool summary = false, string? wholeSource = null)
    {
        var wall = Stopwatch.StartNew();
        ArgumentNullException.ThrowIfNull(root);
        var document = preloadedDocument ?? await OpenSourceCorpusCatalog.LoadAsync(root, cancellationToken).ConfigureAwait(false);
        if (wholeSource != null)
        { document = ExpandToWholeSource(document, wholeSource, cancellationToken); }
        var selected = SelectMethods(document, maximumMethods);
        var universeSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(
            Path.Combine(root, "tests/SharpProof.Gates", "Corpus", "oss-methods.json"), cancellationToken).ConfigureAwait(false)));
        var batches = wholeSource == null
            ? [selected]
            : selected.Methods.Chunk(WholeSourceBatchSize).Select(batch => selected with { Methods = [.. batch] }).ToImmutableArray();
        var sources = batches.SelectMany(static batch => OpenSourceCorpusRunner.SplitBySource(batch)).ToImmutableArray();
        ImmutableArray<NativeEffectOracleReport> reports;
        if (sources.Length <= 1)
        {
            var local = ImmutableArray.CreateBuilder<NativeEffectOracleReport>();
            if (sources.Length == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ObserveSourceAdaptiveAsync(
                    sources[0],
                    document,
                    root,
                    universeSha256,
                    document.Methods.Length,
                    local,
                    allocations,
                    purity,
                    capabilities,
                    summary,
                    allowAdaptiveSplit: wholeSource != null,
                    maximumManifestBytes: CompilerManifestArtifactFile.MaximumBytes,
                    cancellationToken).ConfigureAwait(false);
            }
            reports = local.ToImmutable();
        }
        else
        {
            var sourceReports = await Task.WhenAll(sources.Select(source => Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var local = ImmutableArray.CreateBuilder<NativeEffectOracleReport>();
                await ObserveSourceAdaptiveAsync(
                    source,
                    document,
                    root,
                    universeSha256,
                    document.Methods.Length,
                    local,
                    allocations,
                    purity,
                    capabilities,
                    summary,
                    allowAdaptiveSplit: wholeSource != null,
                    maximumManifestBytes: CompilerManifestArtifactFile.MaximumBytes,
                    cancellationToken).ConfigureAwait(false);
                return local.ToImmutable();
            }, cancellationToken))).ConfigureAwait(false);
            reports = [.. sourceReports.SelectMany(static batch => batch)];
        }
        var rows = reports.SelectMany(static report => report.Rows).OrderBy(static row => row.MethodId, StringComparer.Ordinal).ToImmutableArray();
        return Summarize(universeSha256, document.Methods.Length, rows, wall.Elapsed.TotalSeconds) with
        {
            ContractKind = reports[0].ContractKind,
            ReachableSourceBodyCount = reports.Sum(static report => report.ReachableSourceBodyCount),
            ReachableSourceMayDivergeCount = reports.Sum(static report => report.ReachableSourceMayDivergeCount),
            ReachableSourceUnknownEffectCount = reports.Sum(static report => report.ReachableSourceUnknownEffectCount)
        };
    }

    internal static OpenSourceCorpusDocument SelectMethods(OpenSourceCorpusDocument document, int maximumMethods)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (maximumMethods < 0 || maximumMethods > document.Methods.Length)
        { throw new ArgumentOutOfRangeException(nameof(maximumMethods)); }
        if (maximumMethods == 0 || maximumMethods == document.Methods.Length)
        { return document; }
        return document with
        {
            Methods = [.. document.Methods.OrderBy(method => method.Id, StringComparer.Ordinal).Take(maximumMethods)]
        };
    }

    internal static async Task ObserveSourceAdaptiveAsync(
        OpenSourceCorpusDocument sourceBatch,
        OpenSourceCorpusDocument loaded,
        string root,
        string universeSha256,
        int universeMethodCount,
        ImmutableArray<NativeEffectOracleReport>.Builder reports,
        bool allocations,
        bool purity,
        bool capabilities,
        bool summary,
        bool allowAdaptiveSplit,
        int maximumManifestBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceBatch);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(universeSha256);
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumManifestBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            sourceBatch, loaded, cancellationToken, allocations, purity, capabilities, summary);
        var methodIds = sourceBatch.Methods.Select(static method => method.Id).ToImmutableArray();
        var canSplit = allowAdaptiveSplit && sourceBatch.Methods.Length > 1;
        var report = await TryObserveAsync(
            compilation,
            methodIds,
            root,
            universeSha256,
            universeMethodCount,
            allocations,
            purity,
            capabilities,
            summary,
            canSplit,
            maximumManifestBytes,
            cancellationToken).ConfigureAwait(false);
        if (report is not null)
        {
            reports.Add(report);
            return;
        }

        var midpoint = sourceBatch.Methods.Length / 2;
        await ObserveSourceAdaptiveAsync(
            sourceBatch with { Methods = [.. sourceBatch.Methods.Take(midpoint)] },
            loaded,
            root,
            universeSha256,
            universeMethodCount,
            reports,
            allocations,
            purity,
            capabilities,
            summary,
            allowAdaptiveSplit: true,
            maximumManifestBytes,
            cancellationToken).ConfigureAwait(false);
        await ObserveSourceAdaptiveAsync(
            sourceBatch with { Methods = [.. sourceBatch.Methods.Skip(midpoint)] },
            loaded,
            root,
            universeSha256,
            universeMethodCount,
            reports,
            allocations,
            purity,
            capabilities,
            summary,
            allowAdaptiveSplit: true,
            maximumManifestBytes,
            cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsCompilerManifestByteLimitError(JsonException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Message.Contains("The compiler manifest is ", StringComparison.Ordinal) &&
            exception.Message.Contains("byte limit", StringComparison.Ordinal);
    }

    internal static OpenSourceCorpusDocument ExpandToWholeSource(
        OpenSourceCorpusDocument document, string sourceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sourceId);
        var files = document.Files.Where(file => string.Equals(file.SourceId, sourceId, StringComparison.Ordinal)).ToImmutableArray();
        if (files.IsEmpty)
        { throw new ArgumentException($"The corpus pins no source named '{sourceId}'.", nameof(sourceId)); }
        var parseOptions = OpenSourceCorpusCatalog.GetParseOptions(OpenSourceCorpusCatalog.GetCompilationOptions(document, sourceId));
        var methods = ImmutableArray.CreateBuilder<OpenSourceCorpusMethod>();
        var hashes = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var file in files.OrderBy(static file => file.Path, StringComparer.Ordinal))
        {
            var tree = CSharpSyntaxTree.ParseText(OpenSourceCorpusCatalog.NormalizeLineEndings(file.Content), parseOptions, file.Path,
                cancellationToken: cancellationToken);
            foreach (var method in tree.GetCompilationUnitRoot(cancellationToken).DescendantNodes()
                         .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().OrderBy(static method => method.SpanStart))
            {
                var hash = OpenSourceCorpusCatalog.ComputeNormalizedSha256(OpenSourceCorpusCatalog.GetDeclaration(method));
                if (!OpenSourceCorpusImporter.IsCandidate(method) || !hashes.Add(hash))
                { continue; }
                var lines = tree.GetLineSpan(method.Span, cancellationToken);
                methods.Add(new OpenSourceCorpusMethod($"ALL{methods.Count + 1:D5}", sourceId, file.Path,
                    lines.StartLinePosition.Line + 1, lines.EndLinePosition.Line + 1, hash, method.Identifier.ValueText,
                    "effects", CorpusVerdict.Unknown, CorpusSupport.IntentionallyUnsupported));
            }
        }
        return document with { Files = files, Methods = methods.ToImmutable() };
    }

    internal static async Task<NativeEffectOracleReport> ObserveAsync(CSharpCompilation compilation,
        ImmutableArray<string> methodIds, string root, string universeSha256, int universeMethodCount, CancellationToken cancellationToken,
        bool allocations = false, bool purity = false, bool capabilities = false, bool summary = false)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(universeSha256);
        if (methodIds.IsDefault)
        { throw new ArgumentException("An oracle universe must be initialized.", nameof(methodIds)); }
        return (await TryObserveAsync(
            compilation,
            methodIds,
            root,
            universeSha256,
            universeMethodCount,
            allocations,
            purity,
            capabilities,
            summary,
            returnNullWhenManifestExceedsLimit: false,
            maximumManifestBytes: CompilerManifestArtifactFile.MaximumBytes,
            cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task<NativeEffectOracleReport?> TryObserveAsync(
        CSharpCompilation compilation,
        ImmutableArray<string> methodIds,
        string root,
        string universeSha256,
        int universeMethodCount,
        bool allocations,
        bool purity,
        bool capabilities,
        bool summary,
        bool returnNullWhenManifestExceedsLimit,
        int maximumManifestBytes,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(universeSha256);
        var wall = Stopwatch.StartNew();
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(root);
        var selectedModeCount = (allocations ? 1 : 0) + (purity ? 1 : 0) +
            (capabilities ? 1 : 0) + (summary ? 1 : 0);
        if (selectedModeCount > 1)
        { throw new ArgumentException("An oracle run must select exactly one effect contract.", nameof(purity)); }
        if (methodIds.IsDefaultOrEmpty || methodIds.Any(string.IsNullOrWhiteSpace) || methodIds.Distinct(StringComparer.Ordinal).Count() != methodIds.Length ||
            methodIds.Length > universeMethodCount)
        { throw new ArgumentException("An oracle universe must have unique, nonempty method identities.", nameof(methodIds)); }
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build();
        var targets = discovery.Targets.Values.Where(target => OpenSourceCorpusRunner.CorpusMethodId(target.Declaration) != null)
            .ToImmutableDictionary(target => OpenSourceCorpusRunner.CorpusMethodId(target.Declaration)!, StringComparer.Ordinal);
        if (!targets.Keys.ToImmutableHashSet(StringComparer.Ordinal).SetEquals(methodIds))
        { throw new InvalidDataException("The declared exception probes do not equal the selected corpus universe."); }
        var artifact = CompilerManifestArtifactProducer.Create(compilation, root, "net9.0", WorkerFeatureSet.Effects,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, cancellationToken);
        string json;
        try
        {
            json = CompilerManifestArtifactJson.SerializeProducerValidated(artifact, cancellationToken);
        }
        catch (JsonException exception) when (returnNullWhenManifestExceedsLimit && IsCompilerManifestByteLimitError(exception))
        {
            return null;
        }
        if (returnNullWhenManifestExceedsLimit && Encoding.UTF8.GetByteCount(json) > maximumManifestBytes)
        {
            return null;
        }
        var validatedArtifact = CompilerManifestArtifactJson.DeserializePrepared(json, out var preparations, cancellationToken);
        return await ObservePreparedAsync(
            compilation,
            methodIds,
            discovery,
            validatedArtifact,
            preparations,
            universeSha256,
            universeMethodCount,
            wall,
            allocations,
            purity,
            capabilities,
            summary,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<NativeEffectOracleReport> ObservePreparedAsync(
        CSharpCompilation compilation,
        ImmutableArray<string> methodIds,
        ClaimManifestBuildResult discovery,
        CompilerManifestArtifact validatedArtifact,
        ImmutableArray<CompilerCallablePreparation> preparations,
        string universeSha256,
        int universeMethodCount,
        CancellationToken cancellationToken,
        bool allocations = false,
        bool purity = false,
        bool capabilities = false,
        bool summary = false)
    {
        return await ObservePreparedAsync(
            compilation,
            methodIds,
            discovery,
            validatedArtifact,
            preparations,
            universeSha256,
            universeMethodCount,
            Stopwatch.StartNew(),
            allocations,
            purity,
            capabilities,
            summary,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<NativeEffectOracleReport> ObservePreparedAsync(
        CSharpCompilation compilation,
        ImmutableArray<string> methodIds,
        ClaimManifestBuildResult discovery,
        CompilerManifestArtifact validatedArtifact,
        ImmutableArray<CompilerCallablePreparation> preparations,
        string universeSha256,
        int universeMethodCount,
        Stopwatch wall,
        bool allocations,
        bool purity,
        bool capabilities,
        bool summary,
        CancellationToken cancellationToken)
    {
        var sourceSummaries = validatedArtifact.ReachableSource is { } source
            ? EffectSummaryFixpoint.ComputeValidated(source, cancellationToken)
            : ImmutableSortedDictionary<string, SourceEffectSummary>.Empty;
        var targets = discovery.Targets.Values.Where(target => OpenSourceCorpusRunner.CorpusMethodId(target.Declaration) != null)
            .ToImmutableDictionary(target => OpenSourceCorpusRunner.CorpusMethodId(target.Declaration)!, StringComparer.Ordinal);
        if (!targets.Keys.ToImmutableHashSet(StringComparer.Ordinal).SetEquals(methodIds))
        { throw new InvalidDataException("The declared exception probes do not equal the selected corpus universe."); }
        var owned = preparations.ToImmutableDictionary(preparation => preparation.Entry.CallableId, StringComparer.Ordinal);
        await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false);
        var orderedIds = methodIds.OrderBy(static id => id, StringComparer.Ordinal).ToImmutableArray();
        using var oracle = new NativeExceptionWitnessOracle(compilation);
        using var allocationOracle = new NativeAllocationWitnessOracle(compilation);
        var rows = new NativeEffectOracleRow[orderedIds.Length];
        var budgets = new WorkerBudgets();
        var maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);
        await Parallel.ForAsync(
            0,
            orderedIds.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                var id = orderedIds[index];
                var target = targets[id];
                var preparation = owned[target.Entry.CallableId];
                var claim = preparation.EffectClaims.Single(claim => claim.ContractKind == (summary ? WorkerEffectContractKind.EffectContract
                    : capabilities ? WorkerEffectContractKind.AllowedCapabilities
                    : purity ? WorkerEffectContractKind.EnforcePure : allocations
                    ? WorkerEffectContractKind.ZeroAllocations : WorkerEffectContractKind.DoesNotThrow));
                var evidence = summary
                    ? await NativeEffectSiteVerifier.VerifyEffectContractAsync(preparation, budgets, ct).ConfigureAwait(false)
                    : capabilities
                    ? await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(preparation, budgets, ct).ConfigureAwait(false)
                    : purity
                    ? await NativeEffectSiteVerifier.VerifyPurityAsync(preparation, budgets, ct).ConfigureAwait(false)
                    : allocations
                    ? await NativeEffectSiteVerifier.VerifyAsync(preparation, budgets, ct).ConfigureAwait(false)
                    : (await NativeExceptionEffectVerifier.VerifyClaimsAsync(preparation, budgets, ct).ConfigureAwait(false))[claim.ClaimId];
                var outcome = evidence.Outcome switch
                {
                    ProvenOutcome => WorkerClaimOutcome.Proven,
                    RefutedOutcome => WorkerClaimOutcome.Refuted,
                    _ => WorkerClaimOutcome.Unknown
                };
                RequireReplayValidatedWitness(evidence, allocations, purity, capabilities, summary);
                var checkAllocation = allocations || summary && evidence.AllocationWitness != null;
                var allocationObservation = checkAllocation && outcome is WorkerClaimOutcome.Proven or WorkerClaimOutcome.Refuted
                    ? allocationOracle.Check(target.Method, preparation.Total ?? throw new InvalidDataException("A native effect verdict has no total body to replay."), evidence, outcome, ct) : null;
                var writeObservation = summary && outcome == WorkerClaimOutcome.Refuted && evidence.WriteWitness != null
                    ? NativeStaticWriteWitnessOracle.Check(compilation, target.Method, preparation.Total ?? throw new InvalidDataException("A native effect verdict has no total body to replay."), evidence, ct) : null;
                var runtime = writeObservation?.RuntimeOracle ?? (summary && evidence.LockWitness != null ? "LockOracleNotRun"
                    : capabilities ? "CapabilityOracleNotRun" : purity ? "PurityOracleNotRun" : checkAllocation ? allocationObservation?.RuntimeOracle ?? "NotRun" : outcome == WorkerClaimOutcome.Refuted
                    ? await oracle.CheckAsync(target.Method, preparation.Total ?? throw new InvalidDataException("A native effect verdict has no total body to replay."), evidence.EntryModel, evidence.ExceptionWitness!, ct).ConfigureAwait(false)
                    : "NotRun");
                rows[index] = new(id, preparation.Entry.CallableId, outcome, evidence.Reason,
                    preparation.Total != null, preparation.Total?.IsBodyAbstraction == true,
                    evidence.ExceptionWitness?.Kind.ToString(), runtime)
                {
                    AllocationIlOracle = allocationObservation?.IlOracle ?? "NotRun",
                    RuntimeChecks = writeObservation?.RuntimeChecks ?? allocationObservation?.RuntimeChecks ?? 0,
                    AllocatedBytes = allocationObservation?.AllocatedBytes
                };
            }).ConfigureAwait(false);
        return Summarize(universeSha256, universeMethodCount, [.. rows], wall.Elapsed.TotalSeconds) with
        {
            ContractKind = summary ? "EffectContract" : capabilities ? "AllowedCapabilities" : purity ? "EnforcePure" : allocations ? "ZeroAllocations" : "DoesNotThrow",
            ReachableSourceBodyCount = sourceSummaries.Count,
            ReachableSourceMayDivergeCount = sourceSummaries.Values.Count(summary => summary.MayDiverge),
            ReachableSourceUnknownEffectCount = sourceSummaries.Values.Count(summary =>
                summary.UnknownEffects != SourceMayEffect.None || summary.UnknownExceptions)
        };
    }

    internal static void RequireReplayValidatedWitness(PassiveCallableCheckResult evidence,
        bool allocations = false, bool purity = false, bool capabilities = false, bool summary = false)
    {
        if (evidence.Outcome is RefutedOutcome && (summary
            ? evidence.WriteWitness == null && evidence.LockWitness == null && evidence.AllocationWitness == null && evidence.ExceptionWitness == null
            : capabilities ? evidence.LockWitness == null
            : purity ? evidence.WriteWitness == null && evidence.LockWitness == null : allocations ? evidence.AllocationWitness == null : evidence.ExceptionWitness == null))
        { throw new InvalidDataException("A native effect refutation has no replay-validated witness."); }
    }

    internal static NativeEffectOracleReport Summarize(string universeSha256, int universeMethodCount,
        ImmutableArray<NativeEffectOracleRow> rows, double wallSeconds)
    {
        System.ArgumentNullException.ThrowIfNull(universeSha256);
        if (rows.IsDefaultOrEmpty || rows.Length > universeMethodCount || rows.Any(row => row is null || string.IsNullOrWhiteSpace(row.MethodId)) ||
            rows.Select(row => row.MethodId).Distinct(StringComparer.Ordinal).Count() != rows.Length)
        { throw new ArgumentException("Oracle rows do not define a unique covered universe.", nameof(rows)); }
        var runtimeContradictions = rows.Count(row => row.RuntimeOracle == "Contradiction");
        return new(universeSha256, universeMethodCount, rows.Length, rows.Length == universeMethodCount,
            rows.Count(row => row.NativeOutcome == WorkerClaimOutcome.Proven), rows.Count(row => row.NativeOutcome == WorkerClaimOutcome.Refuted),
            rows.Count(row => row.RuntimeOracle == "Confirmed"), runtimeContradictions, wallSeconds, rows,
            rows.Where(row => row.NativeOutcome == WorkerClaimOutcome.Unknown).GroupBy(row => row.NativeReason.ToString(), StringComparer.Ordinal)
                .ToImmutableDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
            runtimeContradictions == 0);
    }
}
