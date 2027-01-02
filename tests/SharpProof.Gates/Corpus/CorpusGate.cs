using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using SharpProof.Analyzer;
using Microsoft.CodeAnalysis.CSharp;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Compiler.Semantics;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Corpus;

internal sealed record CorpusGateResult(
    bool Passed,
    int CaseCount,
    int BaseCaseCount,
    int OpenSourceMethodCount,
    int SupportedOpenSourceMethodCount,
    int OpenSourceFileCount,
    int SyntheticSeedCount,
    int VariantCount,
    int DiagnosticCount,
    int SupportedCaseCount,
    int IntentionallyUnsupportedCaseCount,
    int SupportedUnknownCount,
    int UnknownCount,
    int SilentUnknownCount,
    int TotalUnknownCount,
    double UnknownRate,
    double SilentUnknownRate,
    double TotalUnknownRate,
    int CacheReplayCount,
    int FreshReplayCount,
    ImmutableArray<CorpusUnknownReasonCount> UnknownReasons,
    ImmutableArray<string> AllowedDegradations,
    ImmutableArray<string> Failures)
{
    public ImmutableArray<CorpusUnknownReasonCount> UnknownReasons { get; init; } = UnknownReasons.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(UnknownReasons)) : UnknownReasons;
    public ImmutableArray<string> AllowedDegradations { get; init; } = AllowedDegradations.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(AllowedDegradations)) : AllowedDegradations;
    public ImmutableArray<string> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;

    public ImmutableArray<CorpusSourceCoverage> OpenSourceCoverage { get; init; } = [];
}

internal sealed record ContractCallCensus(int PublicOwners, int PotentialCalls, int BoundRequires,
    bool Complete, bool Unpublished, bool ManifestUnchanged, ImmutableArray<string> Failures)
{
    public ImmutableArray<string> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;
}

internal readonly record struct ContractPhysicalSpan(string Document, int Start, int Length)
{
    public string Document { get; init; } = Document ?? throw new System.ArgumentNullException(nameof(Document));
}
internal readonly record struct ContractCoverageKey(string OwnerId, string CalleeIdentity, int ClauseOrdinal,
    ContractPhysicalSpan Call, ContractPhysicalSpan Clause)
{
    public ContractPhysicalSpan Call { get; init; } = Call.Document is null ? throw new ArgumentException("A document is required.", nameof(Call)) : Call;
    public ContractPhysicalSpan Clause { get; init; } = Clause.Document is null ? throw new ArgumentException("A document is required.", nameof(Clause)) : Clause;
    public string OwnerId { get; init; } = OwnerId ?? throw new System.ArgumentNullException(nameof(OwnerId));
    public string CalleeIdentity { get; init; } = CalleeIdentity ?? throw new System.ArgumentNullException(nameof(CalleeIdentity));
}
internal sealed record ContractCoverageMatch(int Expected, int Matched, ImmutableArray<string> Failures)
{
    public ImmutableArray<string> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;
}

internal sealed class CorpusObservationCache
{
    private readonly ConcurrentDictionary<string, Entry> _sources = new(StringComparer.Ordinal);
    private readonly Entry _synthetic = new();

    internal Task<ImmutableArray<CorpusObservation>> GetOrAddSyntheticAsync(
        Func<CancellationToken, Task<ImmutableArray<CorpusObservation>>> factory,
        CancellationToken cancellationToken)
    {
        return _synthetic.GetOrCreateAsync(factory, cancellationToken);
    }

    internal Task<ImmutableArray<CorpusObservation>> GetOrAddSourceAsync(
        string fingerprint,
        Func<CancellationToken, Task<ImmutableArray<CorpusObservation>>> factory,
        CancellationToken cancellationToken)
    {
        var entry = _sources.GetOrAdd(fingerprint, static _ => new Entry());
        return entry.GetOrCreateAsync(factory, cancellationToken);
    }

    private sealed class Entry
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private ImmutableArray<CorpusObservation> _value;

        internal async Task<ImmutableArray<CorpusObservation>> GetOrCreateAsync(
            Func<CancellationToken, Task<ImmutableArray<CorpusObservation>>> factory,
            CancellationToken cancellationToken)
        {
            if (!_value.IsDefault)
            {
                return _value;
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_value.IsDefault)
                {
                    _value = await factory(cancellationToken).ConfigureAwait(false);
                }
                return _value;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}

internal static class CorpusGate
{
    internal static ContractCallCensus CensusContractCalls(CSharpCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        var baseline = new ClaimManifestBuilder(compilation).Build();
        var shadow = new ClaimManifestBuilder(compilation).Build(includePotentialCallShadow: true);
        var inventory = shadow.PotentialCalls ??
            throw new InvalidOperationException("Potential-call shadow inventory was not produced.");
        var owners = inventory.Owners.Where(static owner =>
            owner.Method.DeclaredAccessibility == Accessibility.Public).ToImmutableArray();
        var calls = owners.SelectMany(static owner => owner.Calls).ToImmutableArray();
        var failures = ImmutableArray.CreateBuilder<string>();
        failures.AddRange(inventory.Gaps.Select(static gap => gap.Reason));
        var boundRequires = 0;
        foreach (var call in calls)
        {
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, call.Target);
            var binding = new TotalContractBinder(compilation, factory).BindTotalRequires(context);
            if (!binding.IsSuccess)
            { failures.Add(binding.Failure.ToString()); continue; }
            boundRequires += binding.Clauses.Count(static clause => clause.Kind == BoundContractKind.Requires);
        }
        return new(owners.Length, calls.Length, boundRequires,
            owners.All(static owner => owner.DiscoveryComplete),
            owners.All(owner => !baseline.Manifest.Callables.Any(entry => entry is null ? throw new System.ArgumentNullException(nameof(entry)) : (entry.CallableId == owner.CallableId))),
            JsonSerializer.Serialize(baseline.Manifest) == JsonSerializer.Serialize(shadow.Manifest), failures.ToImmutable());
    }

    internal static ContractCoverageMatch MatchNativeContractCalls(CSharpCompilation compilation,
        IEnumerable<CompilerTotalCallablePreparation> bodies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(bodies);
        var failures = ImmutableArray.CreateBuilder<string>();
        var snapshots = CompilerCompilationCapture.CaptureTrees(compilation, cancellationToken);
        var documents = ImmutableDictionaryCapture.Create(compilation.SyntaxTrees.Select((tree, index) => ((index < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(index)) : (tree is null ? throw new System.ArgumentNullException(nameof(tree)) : ((Tree: tree, Path: snapshots[index].Path)))))
            , static row => row.Tree, static row => row.Path);
        var expected = ImmutableHashSet.CreateBuilder<ContractCoverageKey>();
        var expectedOrder = ImmutableArray.CreateBuilder<ContractCoverageKey>();
        var inventory = new ClaimManifestBuilder(compilation).BuildPotentialCallShadow();
        failures.AddRange(inventory.Gaps.Select(static gap => gap.Reason));
        foreach (var owner in inventory.Owners.Where(static owner => owner.Method.DeclaredAccessibility == Accessibility.Public))
        {
            foreach (var call in owner.Calls)
            {
                if (call.OriginKind != PotentialRequiresCallOrigin.Operation || call.Target.DeclaringSyntaxReferences.Length != 1)
                { failures.Add("UnsupportedClauseOwner:" + owner.CallableId); continue; }
                var callDocument = documents[call.Syntax.SyntaxTree];
                var factory = new IrFactory();
                var context = new TotalLoweringContext(factory, call.Target);
                var binding = new TotalContractBinder(compilation, factory).BindTotalRequires(context, cancellationToken);
                if (!binding.IsSuccess)
                { failures.Add("RequiresBindingFailed:" + binding.Failure); continue; }
                var ordinal = 0;
                foreach (var clause in binding.Clauses.Where(static clause => clause.Kind == BoundContractKind.Requires))
                {
                    var span = factory.GetOperationInfo(clause.SourceOperation).SourceSpan!;
                    var syntax = clause.SourceSyntax;
                    if (syntax == null || !documents.TryGetValue(syntax.SyntaxTree, out var document))
                    { failures.Add("ForeignClauseTree:" + owner.CallableId); ordinal++; continue; }
                    var key = new ContractCoverageKey(owner.CallableId, CompilerIdentityBridge.CreateSymbolDisplay(call.Target),
                        ordinal++, new(callDocument, call.Syntax.SpanStart, call.Syntax.Span.Length),
                        new(document, span.Start, span.Length));
                    if (!expected.Add(key))
                    { failures.Add("DuplicateSourceObligation:" + key); }
                    else
                    { expectedOrder.Add(key); }
                }
            }
        }
        var seen = ImmutableHashSet.CreateBuilder<ContractCoverageKey>();
        var matched = ImmutableHashSet.CreateBuilder<ContractCoverageKey>();
        foreach (var body in bodies)
        {
            var instructions = ImmutableDictionaryCapture.Create(body.Program.Blocks.SelectMany(static block => block.Instructions)
                , static instruction => instruction.Id, static instruction => instruction ?? throw new ArgumentNullException(nameof(instruction)));
            foreach (var obligation in body.CallPreconditions)
            {
                var marker = (IrAssignInstruction)instructions[obligation.Instruction];
                var call = body.Program.Factory.GetOperationInfo(marker.Operation).SourceSpan;
                var clause = body.Program.Factory.GetOperationInfo(obligation.ClauseSite).SourceSpan;
                if (call == null || clause == null || call.Length == 0 || clause.Length == 0)
                { failures.Add("NativeSourceSpanMissing:" + body.CallableId); continue; }
                var key = new ContractCoverageKey(body.CallableId, obligation.CalleeIdentity, obligation.ClauseOrdinal,
                    new(call.Document, call.Start, call.Length), new(clause.Document, clause.Start, clause.Length));
                if (!seen.Add(key))
                { failures.Add("DuplicateNativeObligation:" + key); }
                else if (!expected.Contains(key))
                { failures.Add("UnexpectedNativeObligation:" + key); }
                else
                { matched.Add(key); }
            }
        }
        foreach (var missing in expectedOrder.Where(key => !matched.Contains(key)))
        { failures.Add("MissingNativeObligation:" + missing); }
        return new(expected.Count, matched.Count, failures.ToImmutable());
    }

    public static Task<CorpusGateResult> RunAsync(
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        return RunAsync(repositoryRoot, observationCache: null, cancellationToken);
    }

    internal static async Task<CorpusGateResult> RunAsync(
        string repositoryRoot,
        CorpusObservationCache? observationCache,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        var openSourceDocument = await OpenSourceCorpusCatalog.LoadAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        var cases = CorpusCatalog.CreateCases(openSourceDocument);
        var openSourceCases = cases
            .Where(static item => item.Origin == CorpusOrigin.OpenSource)
            .ToImmutableArray();
        var corpusDirectory =
            OpenSourceCorpusCatalog.GetCorpusDirectory(repositoryRoot);
        var snapshotPath = Path.Combine(
            corpusDirectory,
            "expected.canonical.snapshot");
        var allowancePath = Path.Combine(
            corpusDirectory,
            "proven-to-unknown.json");
        var unknownReasonRatchetPath = Path.Combine(
            corpusDirectory,
            "unknown-reason-ratchet.json");
        var expected = await LoadSnapshotAsync(snapshotPath, cancellationToken).ConfigureAwait(false);
        var allowances = await LoadAllowancesAsync(allowancePath, cancellationToken).ConfigureAwait(false);
        var unknownReasonRatchet = await LoadUnknownReasonRatchetAsync(
            unknownReasonRatchetPath, cancellationToken).ConfigureAwait(false);
        var observations = await ObserveAllAsync(
                cases,
                openSourceDocument,
                observationCache,
                cancellationToken)
            .ConfigureAwait(false);

        var failures = ImmutableArray.CreateBuilder<string>();
        var usedAllowances = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var allowedDegradations = ImmutableArray.CreateBuilder<string>();

        var casesByIdBuilder = ImmutableDictionary.CreateBuilder<
            string, CorpusCase>(StringComparer.Ordinal);
        var supportedCaseCount = 0;
        var supportedOpenSourceMethodCount = 0;
        var intentionallyUnsupportedCaseCount = 0;
        foreach (var item in cases)
        {
            casesByIdBuilder.Add(item.Id, item);
            if (item.Support == CorpusSupport.Supported)
            {
                supportedCaseCount++;
                if (item.Origin == CorpusOrigin.OpenSource)
                {
                    supportedOpenSourceMethodCount++;
                }
            }
            else if (item.Support == CorpusSupport.IntentionallyUnsupported)
            {
                intentionallyUnsupportedCaseCount++;
            }
        }

        if (expected.Count != cases.Length)
        {
            failures.Add(
                $"Snapshot has {expected.Count} cases but generator produced {cases.Length}.");
        }

        foreach (var item in cases)
        {
            if (expected.TryGetValue(item.Id, out var baseline) &&
                baseline.Verdict != item.SemanticExpectation)
            {
                failures.Add(
                    $"Snapshot verdict for {item.Id} is {baseline.Verdict}, " +
                    $"but its reviewed semantic expectation is " +
                    $"{item.SemanticExpectation}. Do not bless a precision " +
                    $"regression by rewriting the snapshot.");
            }
        }

        foreach (var observation in observations)
        {
            if (!expected.TryGetValue(observation.CaseId, out var baseline))
            {
                failures.Add($"Missing snapshot entry: {observation.CaseId}.");
                continue;
            }
            if (Matches(baseline, observation))
            {
                continue;
            }

            if (baseline.Verdict == CorpusVerdict.Proven &&
                observation.Verdict == CorpusVerdict.Unknown &&
                allowances.TryGetValue(observation.CaseId, out var allowance))
            {
                usedAllowances.Add(observation.CaseId);
                allowedDegradations.Add(
                    $"{observation.CaseId}: {allowance.Reason}");
                continue;
            }
            failures.Add(
                $"Snapshot mismatch for {observation.CaseId}: expected " +
                $"{baseline.ToCanonicalLine()}, actual {observation.ToCanonicalLine()}.");
        }

        foreach (var caseId in expected.Keys.Except(
                     cases.Select(static item => item.Id),
                     StringComparer.Ordinal))
        {
            failures.Add($"Stale snapshot entry: {caseId}.");
        }

        foreach (var allowance in allowances.Values)
        {
            if (!usedAllowances.Contains(allowance.CaseId))
            {
                failures.Add(
                    $"Stale or unnecessary Proven->Unknown allowance: {allowance.CaseId}.");
            }
        }

        failures.AddRange(
            ValidateMetamorphicConsistency(cases, observations));
        var cacheReplayTask = VerifyCacheReplayAsync(
                cases,
                observations,
                cancellationToken);
        var freshReplayTask = VerifyFreshReplayAsync(
                cases,
                observations,
                cancellationToken);
        await Task.WhenAll(cacheReplayTask, freshReplayTask).ConfigureAwait(false);
        failures.AddRange(cacheReplayTask.Result);
        failures.AddRange(freshReplayTask.Result);

        var casesById = casesByIdBuilder.ToImmutable();
        var unknownCount = 0;
        var silentUnknownCount = 0;
        var supportedUnknownCount = 0;
        var diagnosticCount = 0;
        var unknownReasonCounts =
            ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        foreach (var observation in observations)
        {
            var corpusCase = casesById[observation.CaseId];
            diagnosticCount = checked(
                diagnosticCount + observation.Diagnostics.Length);
            if (observation.Verdict == CorpusVerdict.Unknown)
            {
                unknownCount++;
            }
            else if (observation.Verdict == CorpusVerdict.SilentUnknown)
            {
                silentUnknownCount++;
            }

            if (observation.Verdict is
                    CorpusVerdict.Unknown or CorpusVerdict.SilentUnknown)
            {
                if (corpusCase.Support == CorpusSupport.Supported)
                {
                    supportedUnknownCount++;
                }

                var reason = GetUnknownReason(observation);
                unknownReasonCounts[reason] =
                    unknownReasonCounts.TryGetValue(reason, out var count)
                        ? checked(count + 1)
                        : 1;
            }
        }
        var totalUnknownCount = unknownCount + silentUnknownCount;
        failures.AddRange(
            ValidateSupportedUnknownCount(supportedUnknownCount));

        ImmutableArray<CorpusUnknownReasonCount> unknownReasons = [..
            unknownReasonCounts
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .Select(static entry => new CorpusUnknownReasonCount(
                    entry.Key,
                    entry.Value))];
        ValidateUnknownReasonRatchet(
            unknownReasonRatchet,
            unknownReasons,
            totalUnknownCount,
            supportedCaseCount,
            supportedOpenSourceMethodCount,
            failures);
        var observationCount = observations.Length;
        var openSourceCoverage = SummarizeSourceCoverage(openSourceDocument, observations);
        return new CorpusGateResult(
            failures.Count == 0,
            cases.Length,
            CorpusCatalog.Seeds.Length + openSourceCases.Length,
            openSourceCases.Length,
            supportedOpenSourceMethodCount,
            OpenSourceCorpusCatalog.GetSourceFileCount(openSourceDocument),
            CorpusCatalog.Seeds.Length,
            CorpusCatalog.Variants.Length,
            diagnosticCount,
            supportedCaseCount,
            intentionallyUnsupportedCaseCount,
            supportedUnknownCount,
            unknownCount,
            silentUnknownCount,
            totalUnknownCount,
            observationCount == 0
                ? 0
                : unknownCount / (double)observationCount,
            observationCount == 0
                ? 0
                : silentUnknownCount / (double)observationCount,
            observationCount == 0
                ? 0
                : totalUnknownCount / (double)observationCount,
            CorpusCatalog.Seeds.Length,
            CorpusCatalog.Variants.Length,
            unknownReasons,
            allowedDegradations.ToImmutable(),
            failures.ToImmutable())
        { OpenSourceCoverage = openSourceCoverage };
    }

    internal static ImmutableArray<CorpusSourceCoverage> SummarizeSourceCoverage(
        OpenSourceCorpusDocument document,
        ImmutableArray<CorpusObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(document);
        RepositoryParameterGuard.RequireInitialized(observations.IsDefault, nameof(observations), "Array must be initialized.");
        var verdicts = observations.ToImmutableDictionary(
            static observation => observation.CaseId,
            static observation => observation.Verdict,
            StringComparer.Ordinal);
        return [.. document.Sources.Select(source =>
        {
            var methods = document.Methods
                .Where(method => string.Equals(method.SourceId, source.Id, StringComparison.Ordinal))
                .ToImmutableArray();
            var observed = methods
                .Select(method => verdicts.TryGetValue($"{method.Id}.baseline", out var verdict) ? verdict : CorpusVerdict.SilentUnknown)
                .ToImmutableArray();
            return new CorpusSourceCoverage(
                source.Id,
                methods.Length,
                methods.Count(static method => method.Support == CorpusSupport.Supported),
                observed.Count(static verdict => verdict == CorpusVerdict.Proven),
                observed.Count(static verdict => verdict == CorpusVerdict.Refuted),
                observed.Count(static verdict => verdict is CorpusVerdict.Unknown or CorpusVerdict.SilentUnknown));
        })];
    }

    internal static ImmutableArray<string> ValidateSupportedOutcomes(
        ImmutableArray<CorpusCase> cases,
        ImmutableArray<(string CaseId, CorpusVerdict Verdict)> observations)
    {
        return ValidateSupportedUnknownCount(
            CountSupportedUnknown(cases, observations));
    }

    private static ImmutableArray<string> ValidateSupportedUnknownCount(
        int count)
    {
        return count == 0
            ? []
            : [
                $"{count} supported corpus cases produced " +
                "Unknown; supported cases must have an accountable Proven " +
                "or Refuted result."
            ];
    }

    private static int CountSupportedUnknown(
        ImmutableArray<CorpusCase> cases,
        ImmutableArray<(string CaseId, CorpusVerdict Verdict)> observations)
    {
        RepositoryParameterGuard.RequireInitialized(cases.IsDefault, nameof(cases), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(observations.IsDefault, nameof(observations), "Array must be initialized.");
        var casesById = cases.ToImmutableDictionary(
            static item => item.Id,
            StringComparer.Ordinal);
        return observations.Count(observation =>
            casesById.TryGetValue(observation.CaseId, out var item) &&
            item.Support == CorpusSupport.Supported &&
            observation.Verdict is
                CorpusVerdict.Unknown or CorpusVerdict.SilentUnknown);
    }

    internal static ImmutableArray<string> ValidateMetamorphicConsistency(
        ImmutableArray<CorpusCase> cases,
        ImmutableArray<CorpusObservation> observations)
    {
        RepositoryParameterGuard.RequireInitialized(cases.IsDefault, nameof(cases), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(observations.IsDefault, nameof(observations), "Array must be initialized.");
        var failures = ImmutableArray.CreateBuilder<string>();
        var observationsById = observations.ToImmutableDictionary(
            static observation => observation.CaseId,
            StringComparer.Ordinal);
        foreach (var seed in cases
                     .Where(static item =>
                         item.Origin == CorpusOrigin.SyntheticMetamorphic)
                     .GroupBy(static item => item.SeedId, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var baselineCase = seed.Single(static item =>
                item.Variant == CorpusVariant.Baseline);
            var baseline = observationsById[baselineCase.Id];
            var baselineDiagnosticClasses = GetDiagnosticClasses(baseline);
            foreach (var item in seed
                         .Where(static item =>
                             item.Variant != CorpusVariant.Baseline)
                         .OrderBy(static item => item.Variant))
            {
                var observation = observationsById[item.Id];
                if (observation.SemanticOutcome != baseline.SemanticOutcome)
                {
                    failures.Add(
                        $"Metamorphic variant {item.Id} changed semantic " +
                        $"outcome from {baseline.SemanticOutcome} to " +
                        $"{observation.SemanticOutcome} relative to " +
                        $"{baseline.CaseId}.");
                }

                var diagnosticClasses = GetDiagnosticClasses(observation);
                if (!baselineDiagnosticClasses.SequenceEqual(
                        diagnosticClasses,
                        StringComparer.Ordinal))
                {
                    failures.Add(
                        $"Metamorphic variant {item.Id} changed diagnostic " +
                        $"classes from [{string.Join(", ", baselineDiagnosticClasses)}] " +
                        $"to [{string.Join(", ", diagnosticClasses)}] " +
                        $"relative to {baseline.CaseId}.");
                }
            }
        }
        return failures.ToImmutable();
    }

    private static ImmutableArray<string> GetDiagnosticClasses(
        CorpusObservation observation)
    {
        System.ArgumentNullException.ThrowIfNull(observation);
        return [.. observation.Diagnostics.Select(static diagnostic =>
        {
            System.ArgumentNullException.ThrowIfNull(diagnostic);
            var diagnosticSpan = diagnostic.AsSpan();
            var idSeparator = diagnosticSpan.IndexOf('@');
            var locationSeparator = idSeparator + 1 +
                diagnosticSpan[(idSeparator + 1)..].IndexOf('@');
            return diagnostic[..locationSeparator];
        })];
    }

    private static async Task<(string Snapshot, string ReasonTable)> RenderActualSnapshotAsync(
        OpenSourceCorpusDocument openSourceDocument,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(openSourceDocument);
        var observations = await ObserveAllAsync(
                CorpusCatalog.CreateSyntheticCases(),
                openSourceDocument,
                observationCache: null,
                cancellationToken)
            .ConfigureAwait(false);
        var snapshot = CorpusSnapshotFormat.Render(
            observations
                .Select(static observation => observation.ToCanonicalLine())
                .OrderBy(static line => line, StringComparer.Ordinal));
        return (snapshot, OpenSourceReasonTable.Render(openSourceDocument, observations));
    }

    public static async Task WriteActualSnapshotAsync(
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        var import = await OpenSourceCorpusImporter.PrepareIfRequestedAsync(
                repositoryRoot,
                cancellationToken)
            .ConfigureAwait(false);
        var document = import?.Document ??
            await OpenSourceCorpusCatalog.LoadAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        var corpusDirectory =
            OpenSourceCorpusCatalog.GetCorpusDirectory(repositoryRoot);
        var snapshotPath = Path.Combine(
            corpusDirectory,
            "expected.canonical.snapshot");
        var (snapshot, reasonTable) = await RenderActualSnapshotAsync(
                document,
                cancellationToken)
            .ConfigureAwait(false);
        var updates = import?.Updates.ToBuilder() ?? ImmutableArray.CreateBuilder<CorpusFileUpdate>();
        updates.Add(new CorpusFileUpdate(snapshotPath, snapshot));
        await CorpusFileTransaction.WriteAllAsync(
                corpusDirectory,
                updates.ToImmutable(),
                cancellationToken)
            .ConfigureAwait(false);

        var reports = Directory.CreateDirectory(Path.Combine(repositoryRoot, "artifacts", "corpus"));
        await File.WriteAllTextAsync(Path.Combine(reports.FullName, OpenSourceReasonTable.FileName),
            reasonTable, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<CorpusObservation> ObserveCaseAsync(
        CorpusCase item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var compilation = AnalyzerGateHost.CreateValidatedCompilation(
            item.Source,
            cancellationToken);
        var analysis = await AnalyzerGateHost.AnalyzeWithSemanticOutcomesAsync(
                compilation,
                item.Mode,
                cancellationToken)
            .ConfigureAwait(false);
        return Observe(
            item,
            analysis,
            await NativeOutcomeAsync(item, compilation, cancellationToken)
                .ConfigureAwait(false));
    }

    private static async Task<CorpusObservation> ReplayCaseAsync(
        CorpusCase item,
        WorkerClaimOutcome? nativeOutcome,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(item);
        var analysis = await AnalyzerGateHost.AnalyzeWithSemanticOutcomesAsync(
                item.Source,
                item.Mode,
                cancellationToken)
            .ConfigureAwait(false);
        return Observe(item, analysis, nativeOutcome);
    }

    private static async Task<WorkerClaimOutcome?> NativeOutcomeAsync(
        CorpusCase item,
        CSharpCompilation compilation,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        System.ArgumentNullException.ThrowIfNull(item);
        var verdicts = (await NativeCorpusVerifier.VerifyAsync(compilation, cancellationToken)
            .ConfigureAwait(false)).Where(static verdict => verdict.Method.DeclaredAccessibility == Accessibility.Public).ToImmutableArray();
        return verdicts.Length switch
        {
            0 => null,
            1 => verdicts[0].Outcome,
            _ => throw new InvalidOperationException($"Corpus case {item.Id} has {verdicts.Length} public verified callables.")
        };
    }

    private static async Task<ImmutableArray<CorpusObservation>> ObserveAllAsync(
        ImmutableArray<CorpusCase> cases,
        OpenSourceCorpusDocument openSourceDocument,
        CorpusObservationCache? observationCache,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(openSourceDocument);
        RepositoryParameterGuard.RequireInitialized(cases.IsDefault, nameof(cases), "Array must be initialized.");
        var syntheticCases = cases.Where(static item => item.Origin == CorpusOrigin.SyntheticMetamorphic).ToImmutableArray();
        var syntheticTask = observationCache is null
            ? ObserveSyntheticAsync(syntheticCases, cancellationToken)
            : observationCache.GetOrAddSyntheticAsync(
                ct => ObserveSyntheticAsync(syntheticCases, ct),
                cancellationToken);
        var openSourceTask = OpenSourceCorpusRunner.ObserveAsync(
                openSourceDocument,
                observationCache,
                cancellationToken);
        await Task.WhenAll(syntheticTask, openSourceTask).ConfigureAwait(false);
        var observations = ImmutableArray.CreateBuilder<CorpusObservation>(
            syntheticTask.Result.Length + openSourceTask.Result.Length);
        observations.AddRange(syntheticTask.Result);
        observations.AddRange(openSourceTask.Result);
        return observations.ToImmutable();
    }

    private static async Task<ImmutableArray<CorpusObservation>> ObserveSyntheticAsync(
        ImmutableArray<CorpusCase> syntheticCases,
        CancellationToken cancellationToken)
    {
        var observations = new CorpusObservation[syntheticCases.Length];
        var maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);
        await Parallel.ForAsync(
            0,
            syntheticCases.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                observations[index] = await ObserveCaseAsync(syntheticCases[index], ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return [.. observations];
    }

    private static CorpusObservation Observe(
        CorpusCase item,
        AnalyzerGateAnalysis analysis,
        WorkerClaimOutcome? nativeOutcome)
    {
        System.ArgumentNullException.ThrowIfNull(analysis);
        System.ArgumentNullException.ThrowIfNull(item);
        var targets = analysis.SemanticOutcomes
            .Where(static outcome =>
                outcome.Accessibility == Accessibility.Public)
            .ToImmutableArray();
        if (targets.Length != 1)
        {
            throw new InvalidOperationException(
                $"Corpus case {item.Id} produced {targets.Length} public-method " +
                "semantic outcomes; exactly one is required.");
        }

        var diagnostics = analysis.Diagnostics
            .Select(diagnostic => CanonicalizeDiagnostic(
                diagnostic,
                analysis.CompilationOptions))
            .OrderBy(static diagnostic => diagnostic, StringComparer.Ordinal)
            .ToImmutableArray();
        var semanticOutcome = targets[0].Outcome;
        var verdict = ToVerdict(
            semanticOutcome,
            nativeOutcome,
            diagnostics.IsDefaultOrEmpty);
        return new CorpusObservation(
            item.Id,
            verdict,
            semanticOutcome,
            diagnostics)
        { NativeOutcome = nativeOutcome };
    }

    private static bool Matches(
        CorpusObservation expected,
        CorpusObservation actual)
    {
        System.ArgumentNullException.ThrowIfNull(actual);
        System.ArgumentNullException.ThrowIfNull(expected);
        return CorpusObservationComparison.Matches(expected, actual);
    }

    private static async Task<ImmutableArray<string>> VerifyCacheReplayAsync(
        ImmutableArray<CorpusCase> cases,
        ImmutableArray<CorpusObservation> firstPass,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(cases.IsDefault, nameof(cases), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(firstPass.IsDefault, nameof(firstPass), "Array must be initialized.");
        var selected = cases.Where(static item => item.Origin == CorpusOrigin.SyntheticMetamorphic).ToImmutableArray();
        var byId = firstPass.ToImmutableDictionary(
            static observation => observation.CaseId,
            StringComparer.Ordinal);
        var perCase = new ImmutableArray<string>[selected.Length];
        var maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);
        await Parallel.ForAsync(
            0,
            selected.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                var item = selected[index];
                var compilation = AnalyzerGateHost.CreateCompilation(
                    item.Source,
                    $"CacheReplay_{item.SeedId}");
                var nativeOutcome = byId[item.Id].NativeOutcome;
                var first = Observe(
                    item,
                    await AnalyzerGateHost.AnalyzeWithSemanticOutcomesAsync(
                            compilation,
                            item.Mode,
                            ct)
                        .ConfigureAwait(false),
                    nativeOutcome);
                var second = Observe(
                    item,
                    await AnalyzerGateHost.AnalyzeWithSemanticOutcomesAsync(
                            compilation,
                            item.Mode,
                            ct)
                        .ConfigureAwait(false),
                    nativeOutcome);
                perCase[index] = CorpusObservationComparison.CompareCached(byId[item.Id], first, second);
            }).ConfigureAwait(false);
        return [.. perCase.SelectMany(static items => items)];
    }

    private static async Task<ImmutableArray<string>> VerifyFreshReplayAsync(
        ImmutableArray<CorpusCase> cases,
        ImmutableArray<CorpusObservation> firstPass,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(cases.IsDefault, nameof(cases), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(firstPass.IsDefault, nameof(firstPass), "Array must be initialized.");
        var selected = cases.Where(static item =>
            item.Origin == CorpusOrigin.SyntheticMetamorphic).ToImmutableArray();
        var expected = firstPass.ToImmutableDictionary(
            static observation => observation.CaseId,
            StringComparer.Ordinal);
        var observations = new CorpusObservation[selected.Length];
        var maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);
        await Parallel.ForAsync(
            0,
            selected.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                observations[index] = await ReplayCaseAsync(selected[index], expected[selected[index].Id].NativeOutcome, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return CorpusObservationComparison.CompareFresh(expected, [.. observations]);
    }

    private static async Task<ImmutableDictionary<string, CorpusObservation>> LoadSnapshotAsync(
        string path, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        var result = ImmutableDictionary.CreateBuilder<
            string,
            CorpusObservation>(StringComparer.Ordinal);
        foreach (var expectation in await CorpusSnapshotFormat.ReadObservationsAsync(path, cancellationToken).ConfigureAwait(false))
        {
            if (!result.TryAdd(
                    expectation.CaseId,
                    expectation))
            {
                throw new InvalidDataException(
                    $"Duplicate corpus snapshot case: {expectation.CaseId}");
            }
        }
        return result.ToImmutable();
    }

    internal static CorpusVerdict ToVerdict(
        AnalyzerSemanticOutcome semanticOutcome,
        WorkerClaimOutcome? nativeOutcome,
        bool hasNoDiagnostics)
    {
        return (semanticOutcome, nativeOutcome) switch
        {
            (AnalyzerSemanticOutcome.Refuted, _) or (_, WorkerClaimOutcome.Refuted) => CorpusVerdict.Refuted,
            (_, WorkerClaimOutcome.Proven) or (AnalyzerSemanticOutcome.Proven, null) => CorpusVerdict.Proven,
            _ when hasNoDiagnostics => CorpusVerdict.SilentUnknown,
            _ => CorpusVerdict.Unknown
        };
    }

    internal static string CanonicalizeDiagnostic(
        Diagnostic diagnostic,
        CompilationOptions compilationOptions)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentNullException.ThrowIfNull(compilationOptions);
        var severity = GetEffectiveSeverity(diagnostic, compilationOptions);
        var location = NormalizeLocation(diagnostic.Location);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var encodedMessage = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(message));
        return $"{diagnostic.Id}@{severity}@{location}@{encodedMessage}";
    }

    private static DiagnosticSeverity GetEffectiveSeverity(
        Diagnostic diagnostic,
        CompilationOptions compilationOptions)
    {
        if (!compilationOptions.SpecificDiagnosticOptions.TryGetValue(
                diagnostic.Id,
                out var action) ||
            action == ReportDiagnostic.Default)
        {
            return diagnostic.Severity;
        }

        return action switch
        {
            ReportDiagnostic.Error => DiagnosticSeverity.Error,
            ReportDiagnostic.Warn => DiagnosticSeverity.Warning,
            ReportDiagnostic.Info => DiagnosticSeverity.Info,
            ReportDiagnostic.Hidden => DiagnosticSeverity.Hidden,
            ReportDiagnostic.Suppress => throw new InvalidOperationException(
                $"Suppressed diagnostic {diagnostic.Id} was reported."),
            _ => diagnostic.Severity
        };
    }

    private static string NormalizeLocation(Location location)
    {
        if (location == Location.None || !location.IsInSource)
        {
            return "none";
        }

        var lineSpan = location.GetMappedLineSpan();
        var path = lineSpan.Path.Replace('\\', '/');
        var start = lineSpan.StartLinePosition;
        var end = lineSpan.EndLinePosition;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{path}:{start.Line + 1}:{start.Character + 1}-" +
            $"{end.Line + 1}:{end.Character + 1}");
    }

    private static string GetUnknownReason(CorpusObservation observation)
    {
        if (observation.Diagnostics.IsDefaultOrEmpty)
        {
            return observation.Verdict == CorpusVerdict.SilentUnknown
                ? "silent-unclassified"
                : "unknown-unclassified";
        }

        return string.Join(
            "+",
            observation.Diagnostics
                .Select(static diagnostic =>
                {
                    System.ArgumentNullException.ThrowIfNull(diagnostic);
                    var separator = diagnostic.IndexOf(
                        '@',
                        StringComparison.Ordinal);
                    return separator < 0
                        ? diagnostic
                        : diagnostic[..separator];
                })
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static diagnostic => diagnostic, StringComparer.Ordinal));
    }

    internal static void ValidateUnknownReasonRatchet(
        CorpusUnknownReasonRatchet ratchet,
        ImmutableArray<CorpusUnknownReasonCount> actual,
        int totalUnknownCount,
        int supportedCaseCount,
        int supportedOpenSourceMethodCount,
        ImmutableArray<string>.Builder failures)
    {
        ArgumentNullException.ThrowIfNull(ratchet);
        ArgumentNullException.ThrowIfNull(failures);
        RepositoryParameterGuard.RequireInitialized(actual.IsDefault, nameof(actual), "Array must be initialized.");
        if (supportedCaseCount < ratchet.MinimumSupportedCases)
        {
            failures.Add(
                "Corpus support regressed from the ratcheted minimum of " +
                $"{ratchet.MinimumSupportedCases} cases to " +
                $"{supportedCaseCount}.");
        }

        if (supportedOpenSourceMethodCount <
            ratchet.MinimumSupportedOpenSourceMethods)
        {
            failures.Add(
                "Supported OSS corpus coverage regressed from the ratcheted " +
                $"minimum of {ratchet.MinimumSupportedOpenSourceMethods} " +
                $"methods to {supportedOpenSourceMethodCount}.");
        }

        if (totalUnknownCount > ratchet.MaximumTotalUnknown)
        {
            failures.Add(
                $"Corpus Unknown count regressed from the ratcheted maximum " +
                $"{ratchet.MaximumTotalUnknown} to {totalUnknownCount}.");
        }

        foreach (var item in actual)
        {
            if (!ratchet.MaximumByReason.TryGetValue(
                    item.Reason,
                    out var maximum))
            {
                failures.Add(
                    $"Corpus produced a new unreviewed Unknown reason " +
                    $"'{item.Reason}' ({item.Count} cases).");
                continue;
            }
            if (item.Count > maximum)
            {
                failures.Add(
                    $"Corpus Unknown reason '{item.Reason}' regressed from " +
                    $"the ratcheted maximum {maximum} to {item.Count}.");
            }
        }

        var observedReasons = actual
            .Select(static item => item.Reason)
            .ToImmutableHashSet(StringComparer.Ordinal);
        foreach (var reason in ratchet.MaximumByReason.Keys
                     .Where(reason => !observedReasons.Contains(reason))
                     .OrderBy(static reason => reason, StringComparer.Ordinal))
        {
            failures.Add(
                $"Corpus Unknown reason '{reason}' is no longer observed; " +
                "remove its stale ratchet ceiling.");
        }
    }

    private static async Task<CorpusUnknownReasonRatchet> LoadUnknownReasonRatchetAsync(
        string path, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        return CorpusInputParsers.ReadUnknownReasonRatchet(document.RootElement);
    }

    private static async Task<ImmutableDictionary<string, ProvenToUnknownAllowance>> LoadAllowancesAsync(
        string path, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        return CorpusInputParsers.ReadAllowances(document.RootElement);
    }
}
