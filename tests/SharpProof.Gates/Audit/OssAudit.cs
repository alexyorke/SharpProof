using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SharpProof.Gates.Corpus;
using SharpProof.Worker;

namespace SharpProof.Gates.Audit;

// Audits the analyzer against real projects. For each pinned corpus repository,
// the oss-corpus audit step has compiled its product projects and recorded their
// compile inputs and resolved references (tests/oss-corpus/build/audit-dump.targets).
// This gate recompiles those inputs, asks the advisory lowering why each method is
// not lowered exactly, and reports what the analyzer cannot account for. It
// publishes no verdict: the output is a backlog of analyzer gaps, ranked by how
// many methods each gap blocks.
internal static class OssAudit
{
    // Test, benchmark, sample, example, demo and documentation projects are not
    // product code. A project is excluded when a segment of its path, directory or file
    // name has one of these words as a dotted component: tests/ by directory, and
    // Quartz.Tests.AspNetCore or Quartz.Examples.Worker by name. The gate applies this
    // rule; the audit step copies the inputs of every project it builds.
    private static readonly Regex NonProductSegment = new(
        @"(^|\.)(tests?|unittests?|integrationtests?|performancetests?|benchmarks?|samples?|demos?|examples?|docs?)(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    // Classification of one method is cancelled after this long and recorded as a
    // finding. A per-repository timeout would discard a whole repository over a few
    // methods; the per-method limit keeps every other result.
    private static readonly TimeSpan MethodTimeLimit = TimeSpan.FromSeconds(10);

    // Projects are audited concurrently, each repository's projects among them: one repository
    // builds the same project for several target frameworks and would otherwise bound the whole
    // run. Each project is single-threaded and independent, so the bound mainly limits memory:
    // each in-flight project holds its own compilation, and a worker above the processor count
    // makes the per-method time limit measure the wait instead of the method.
    // One worker per processor, from 4 to 32; SHARPPROOF_OSS_AUDIT_PARALLELISM sets it exactly.
    private const int MinimumConcurrentProjects = 4;
    private const int MaximumConcurrentProjects = 32;
    private const string ParallelismVariable = "SHARPPROOF_OSS_AUDIT_PARALLELISM";

    // Set to 1 to audit one target framework of each project, the newest, as a rough check while
    // working. Each framework compiles different code, so its totals are not the corpus figures.
    private const string OneFrameworkVariable = "SHARPPROOF_OSS_AUDIT_ONE_FRAMEWORK";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private const string FrameworkFacadeAlias = "__SharpProofAuditFacade";

    private static readonly Lazy<PortableExecutableReference> FrameworkFacade = new(CreateFrameworkFacade);
    private static readonly Lazy<PortableExecutableReference> RuntimeFacade = new(CreateRuntimeFacade);
    private static readonly Lazy<PortableExecutableReference> ContractAttributes = new(CreateContractAttributes);

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    internal static async Task<int> RunAsync(
        string root, IReadOnlyList<string> sourceIds, RepositoryLogger log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(log);
        var runStarted = Stopwatch.GetTimestamp();
        var manifestPath = Path.Combine(root, "tests", "oss-corpus", "sources.json");
        var manifest = JsonSerializer.Deserialize<CorpusManifest>(
            await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false), ReadOptions)
            ?? throw new InvalidDataException("tests/oss-corpus/sources.json is empty.");
        var known = manifest.Sources.Select(static source => source.Id).ToImmutableArray();
        var selected = sourceIds.Count == 0 ? known : [.. sourceIds];
        foreach (var id in selected)
        {
            if (!known.Contains(id, StringComparer.Ordinal))
            {
                throw new ArgumentException($"tests/oss-corpus/sources.json does not list '{id}'.", nameof(sourceIds));
            }
        }

        // The container gate runs in a disposable task clone that does not contain the
        // ignored oss-corpus outputs; the entrypoint exports where they live.
        var auditRoot = Environment.GetEnvironmentVariable("SHARPPROOF_OSS_AUDIT_INPUT_ROOT")
            is { Length: > 0 } inputRoot ? inputRoot : Path.Combine(root, "artifacts", "oss-audit");
        // A missing extraction is an error, not an empty audit. Checking every selected
        // repository before the report files are opened keeps a partial run from
        // overwriting the report with zero totals.
        foreach (var id in selected)
        {
            RequireExtraction(id, Path.Combine(auditRoot, id));
        }

        // A baseline is an earlier report copied next to the extractions.
        var baselineRoot = Path.Combine(Path.GetDirectoryName(auditRoot)!, "oss-audit-baseline");
        if (Directory.Exists(baselineRoot) && !File.Exists(Path.Combine(baselineRoot, "methods.jsonl")))
        {
            throw new FileNotFoundException($"The baseline directory {baselineRoot} has no methods.jsonl.");
        }

        var reportRoot = Path.Combine(root, "artifacts", "oss-audit-report");
        _ = Directory.CreateDirectory(reportRoot);
        // A comparison left by an earlier run does not describe this one.
        File.Delete(Path.Combine(reportRoot, "comparison.md"));
        // Each project writes its methods to a part file while it runs. The parts are joined in
        // the selected order afterwards, repositories in order and each one's projects in the
        // order of their dumps, so methods.jsonl and summary.json do not depend on which
        // project finishes first.
        var partRoot = Path.Combine(reportRoot, "methods-parts");
        if (Directory.Exists(partRoot))
        {
            Directory.Delete(partRoot, recursive: true);
        }

        _ = Directory.CreateDirectory(partRoot);
        var plans = new RepositoryPlan[selected.Length];
        var oneFramework = Environment.GetEnvironmentVariable(OneFrameworkVariable) == "1";
        // Projects and the files within them share one bounded scheduler, so the files of the
        // last large projects spread over the workers the finished ones leave free, and no more
        // methods are classified at once than there are workers.
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = ConcurrentProjects(),
            CancellationToken = cancellationToken,
            TaskScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, ConcurrentProjects()).ConcurrentScheduler,
        };
        // The longest projects start first, so none is left running alone at the end. Each worker
        // takes the next project when it is free; the report is still joined in the selected order.
        var costs = EstimateCosts(selected, Path.Combine(Path.GetDirectoryName(auditRoot)!, "oss-audit-baseline"));
        try
        {
            _ = Parallel.For(0, selected.Length, options, index =>
            {
                plans[index] = PlanRepository(index, selected[index], Path.Combine(auditRoot, selected[index]), partRoot, costs[index], oneFramework,
                    log, cancellationToken);
            });
            log.Info($"Planned {plans.Length} repositories in {Stopwatch.GetElapsedTime(runStarted).TotalSeconds:F0} s.");
            if (oneFramework)
            {
                log.Info($"One target framework per project: {plans.Sum(static plan => plan.OtherFrameworks)} others not audited. " +
                    "These totals are not the corpus figures.");
            }

            var order = plans.SelectMany(static plan => plan.Projects)
                .OrderByDescending(static project => project.Cost)
                .ThenBy(static project => project.Repository).ThenBy(static project => project.Position).ToImmutableArray();
            var sharedReferences = new ConcurrentDictionary<string, Lazy<MetadataReference>>(StringComparer.Ordinal);
            Parallel.ForEach(Partitioner.Create(order, EnumerablePartitionerOptions.NoBuffering), options, project =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var plan = plans[project.Repository];
                using var methods = new StreamWriter(project.PartPath, append: false, Utf8);
                using var others = new StreamWriter(project.PartPath + ".other", append: false, Utf8);
                var summary = AuditProject(plan.Id, project.Dump, plan.AuditDirectory, plan.References, sharedReferences, methods, others, options);
                project.Summary = summary;
                // Progress per project: a repository can take many minutes.
                log.Info($"  {plan.Id} / {summary.Name}: {summary.Methods} methods, {summary.Exact} exact, " +
                    $"{summary.GeneratedSkipped} generated trees skipped, {summary.LoadMs / 1000:F1}s load, {summary.ClassifyMs / 1000:F1}s classify.");
            });
        }
        catch (AggregateException aggregate)
        {
            // Rethrow the first failure, as the serial loop did, rather than the aggregate.
            ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
            throw;
        }

        log.Info($"Audited {plans.Sum(static plan => plan.Projects.Count)} projects by {Stopwatch.GetElapsedTime(runStarted).TotalSeconds:F0} s.");
        var repositories = new List<RepositorySummary>(plans.Length);
        using (var methods = new FileStream(Path.Combine(reportRoot, "methods.jsonl"), FileMode.Create, FileAccess.Write))
        using (var others = new FileStream(Path.Combine(reportRoot, "non-methods.jsonl"), FileMode.Create, FileAccess.Write))
        {
            for (var index = 0; index < plans.Length; index++)
            {
                var summary = SummarizeRepository(plans[index]);
                repositories.Add(summary);
                foreach (var project in plans[index].Projects)
                {
                    using (var part = File.OpenRead(project.PartPath))
                    {
                        await part.CopyToAsync(methods, cancellationToken).ConfigureAwait(false);
                    }

                    using (var part = File.OpenRead(project.PartPath + ".other"))
                    {
                        await part.CopyToAsync(others, cancellationToken).ConfigureAwait(false);
                    }
                }

                log.Info($"{selected[index]}: {summary.Methods} methods in {summary.Projects} projects, {summary.Exact} exact, " +
                    $"{summary.Methods - summary.Exact} not exact, {summary.CompileErrors} compile errors.");
            }
        }

        Directory.Delete(partRoot, recursive: true);

        var report = new AuditSummary { Repositories = repositories, Total = Aggregate(repositories), OneFrameworkPerProject = oneFramework };
        await File.WriteAllTextAsync(Path.Combine(reportRoot, "summary.json"),
            JsonSerializer.Serialize(report, WriteOptions), Utf8, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(reportRoot, "summary.md"),
            RenderMarkdown(report), Utf8, cancellationToken).ConfigureAwait(false);
        log.Info("Wrote artifacts/oss-audit-report: methods.jsonl, non-methods.jsonl, summary.json, summary.md.");
        LogProcessUse(log, runStarted);
        var audited = oneFramework
            ? plans.SelectMany(static plan => plan.Projects.Select(project => (plan.Id, project.Dump.DisplayName))).ToHashSet()
            : null;
        return Directory.Exists(baselineRoot)
            ? CompareWithBaseline(baselineRoot, reportRoot, selected, audited, log)
            : 0;
    }

    // How the run used the machine: busy cores on average, time the collector held every thread
    // still, and how much was allocated. A run that is slow with few busy cores waits on
    // something; one with many busy cores or long pauses needs less work or less allocation.
    private static void LogProcessUse(RepositoryLogger log, long runStarted)
    {
        var elapsed = Stopwatch.GetElapsedTime(runStarted);
        using var process = Process.GetCurrentProcess();
        log.Info(string.Create(CultureInfo.InvariantCulture,
            $"Process: {elapsed.TotalSeconds:F0} s wall, {process.TotalProcessorTime.TotalSeconds:F0} s of processor time " +
            $"({process.TotalProcessorTime / elapsed:F1} cores busy on average of {Environment.ProcessorCount}), " +
            $"collector paused every thread {GC.GetTotalPauseDuration().TotalSeconds:F0} s in " +
            $"{GC.CollectionCount(0)} collections ({GC.CollectionCount(2)} of the oldest generation), " +
            $"{GC.GetTotalAllocatedBytes() / 1_000_000_000.0:F0} GB allocated."));
    }

    private static int ConcurrentProjects()
    {
        return Environment.GetEnvironmentVariable(ParallelismVariable) is { Length: > 0 } text &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var configured) && configured > 0
            ? configured
            : Math.Clamp(Environment.ProcessorCount, MinimumConcurrentProjects, MaximumConcurrentProjects);
    }

    // What each selected repository costs to audit, to order the longest first. The time an earlier
    // report measured is the best estimate; a repository it does not list is ordered by its compile
    // input count already read during planning, avoiding extra filesystem stat passes.
    private static double?[] EstimateCosts(IReadOnlyList<string> selected, string baselineRoot)
    {
        var measured = new Dictionary<string, double>(StringComparer.Ordinal);
        var summaryPath = Path.Combine(baselineRoot, "summary.json");
        if (File.Exists(summaryPath))
        {
            try
            {
                var earlier = JsonSerializer.Deserialize<AuditSummary>(File.ReadAllText(summaryPath, Utf8), ReadOptions);
                foreach (var repository in earlier?.Repositories ?? [])
                {
                    measured[repository.Id] = repository.LoadMs + repository.DiagnosticsMs + repository.ClassifyMs;
                }
            }
            catch (JsonException)
            {
                // An unreadable report only loses the ordering hint.
            }
        }

        var costs = new double?[selected.Count];
        for (var index = 0; index < costs.Length; index++)
        {
            costs[index] = measured.TryGetValue(selected[index], out var milliseconds)
                ? milliseconds
                : null;
        }

        return costs;
    }

    // Writes comparison.md and fails the run when an entry the baseline lowers
    // exactly no longer does.
    private static int CompareWithBaseline(
        string baselineRoot, string reportRoot, IReadOnlyCollection<string> repositories, IReadOnlySet<(string, string)>? projects,
        RepositoryLogger log)
    {
        ArgumentNullException.ThrowIfNull(baselineRoot);
        ArgumentNullException.ThrowIfNull(reportRoot);
        ArgumentNullException.ThrowIfNull(repositories);
        ArgumentNullException.ThrowIfNull(log);
        var selected = repositories.ToHashSet(StringComparer.Ordinal);
        var text = new StringBuilder("# Comparison with the baseline report\n\n");
        var lost = 0;
        var files = new[] { ("Methods", "methods.jsonl"), ("Other entries", "non-methods.jsonl") };
        // A baseline from before non-method entries were recorded has none to compare. The two
        // reports are compared side by side; their results are written in order.
        var results = new AuditComparison.Result?[files.Length];
        Parallel.For(0, files.Length, index =>
        {
            var baseline = Path.Combine(baselineRoot, files[index].Item2);
            if (File.Exists(baseline))
            {
                results[index] = AuditComparison.Compare(
                    File.ReadLines(baseline), File.ReadLines(Path.Combine(reportRoot, files[index].Item2)), selected, projects);
            }
        });
        for (var index = 0; index < files.Length; index++)
        {
            var (title, file) = files[index];
            if (results[index] is not { } result)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $"## {title}\n\nThe baseline has no {file}.\n\n");
                continue;
            }

            lost += result.Lost;
            _ = text.Append(AuditComparison.RenderMarkdown(title, result));
            log.Info($"{title}: {result.Gained} newly exact, {result.Lost} no longer exact, {result.Added} added, {result.Removed} removed.");
        }

        File.WriteAllText(Path.Combine(reportRoot, "comparison.md"), text.ToString(), Utf8);
        return lost == 0 ? 0 : 1;
    }

    private static void RequireExtraction(string id, string auditDirectory)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(auditDirectory);
        if (!Directory.Exists(Path.Combine(auditDirectory, "projects")) ||
            !File.Exists(Path.Combine(auditDirectory, "build-status.txt")))
        {
            throw new DirectoryNotFoundException(
                $"No extraction for '{id}' under {auditDirectory}. Run its audit service first: " +
                $"docker compose -f tests/oss-corpus/builds/{id}/compose.yaml run --rm audit");
        }
    }

    // The projects of one repository that the audit compiles, in the order of their dumps, and what
    // the audit reports of the others. A project carries a share of the repository's estimated cost
    // by its compile inputs, which orders the projects of all repositories longest first.
    private static RepositoryPlan PlanRepository(
        int repository, string id, string auditDirectory, string partRoot, double? cost, bool oneFramework, RepositoryLogger log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(partRoot);
        ArgumentNullException.ThrowIfNull(log);
        var plan = new RepositoryPlan
        {
            Id = id,
            AuditDirectory = auditDirectory,
            Builds = ReadBuildStatus(Path.Combine(auditDirectory, "build-status.txt")),
        };
        var projectsDirectory = Path.Combine(auditDirectory, "projects");
        if (!Directory.Exists(projectsDirectory))
        {
            return plan;
        }

        var partDirectory = Path.Combine(partRoot, $"{repository:D3}-{id}");
        _ = Directory.CreateDirectory(partDirectory);
        var dumps = Directory.GetFiles(projectsDirectory, "*.txt").Order(StringComparer.Ordinal).Select(ReadDump).ToList();
        if (oneFramework)
        {
            var all = dumps.Count;
            dumps = [.. OnePerProject(dumps)];
            plan.OtherFrameworks = all - dumps.Count;
        }

        foreach (var dump in dumps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsProductProject(dump.Project))
            {
                plan.Skipped++;
                continue;
            }

            if (!IsCSharpProject(dump.Project))
            {
                plan.Unaudited.Add($"{dump.DisplayName}: not a C# project ({Path.GetExtension(dump.Project)})");
                log.Error($"  {id} / {dump.DisplayName}: not audited, not a C# project.");
                continue;
            }

            // A custom SDK can use .csproj for another language. Dropping the foreign
            // files would change the project's symbol binding, so skip the whole target.
            if (dump.Compile.FirstOrDefault(IsUnsupportedSource) is { } unsupportedSource)
            {
                var reason = $"unsupported source language in '{RelativePath(unsupportedSource)}'";
                plan.Unaudited.Add($"{dump.DisplayName}: {reason}");
                log.Error($"  {id} / {dump.DisplayName}: not audited, {reason}.");
                continue;
            }

            // A language version the audit compiler cannot represent is reported, not
            // audited under a substituted version.
            if (!LanguageVersionFacts.TryParse(dump.LanguageVersion, out _))
            {
                plan.Unaudited.Add($"{dump.DisplayName}: language version '{dump.LanguageVersion}' is not supported by the audit compiler");
                log.Error($"  {id} / {dump.DisplayName}: not audited, language version '{dump.LanguageVersion}' is not supported.");
                continue;
            }

            var position = plan.Projects.Count;
            plan.Projects.Add(new ProjectWork
            {
                Repository = repository,
                Position = position,
                Dump = dump,
                PartPath = Path.Combine(partDirectory, $"{position:D5}.jsonl"),
            });
        }

        var inputs = plan.Projects.Sum(static project => project.Dump.Compile.Count + 1.0);
        foreach (var project in plan.Projects)
        {
            project.Cost = cost is { } measured
                ? measured * (project.Dump.Compile.Count + 1.0) / inputs
                : project.Dump.Compile.Count + 1.0;
        }

        return plan;
    }

    // One dump of each project file, for the newest framework it builds, in the order of the dumps.
    internal static IEnumerable<ProjectDump> OnePerProject(IReadOnlyList<ProjectDump> dumps)
    {
        ArgumentNullException.ThrowIfNull(dumps);
        var chosen = dumps.GroupBy(static dump => dump.Project, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(static dump => FrameworkRank(dump.TargetFramework)).First())
            .ToHashSet();
        return dumps.Where(chosen.Contains);
    }

    // .NET ranks above .NET Core, .NET Standard and then .NET Framework; within one, the higher
    // version. A platform suffix such as -windows does not change the rank.
    private static (int Family, Version Version) FrameworkRank(string framework)
    {
        var name = framework.Split('-')[0];
        var (family, number) = name.StartsWith("netstandard", StringComparison.Ordinal) ? (1, name["netstandard".Length..])
            : name.StartsWith("netcoreapp", StringComparison.Ordinal) ? (2, name["netcoreapp".Length..])
            : name.StartsWith("net", StringComparison.Ordinal) ? (name.Contains('.', StringComparison.Ordinal) ? 3 : 0, name["net".Length..])
            : (0, string.Empty);
        // A .NET Framework moniker writes its version without dots: net461 is 4.6.1.
        var dotted = number.Contains('.', StringComparison.Ordinal) ? number : string.Join('.', number.ToCharArray());
        return (family, Version.TryParse(dotted, out var version) ? version : new Version(0, 0));
    }

    private static RepositorySummary SummarizeRepository(RepositoryPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var projects = plan.Projects.Select(static project => project.Summary
            ?? throw new InvalidOperationException("A planned project was not audited.")).ToList();
        return new RepositorySummary
        {
            Id = plan.Id,
            Projects = projects.Count,
            SkippedNonProduct = plan.Skipped,
            UnauditedProjects = [.. plan.Unaudited],
            FailedBuilds = plan.Builds.Count(static build => build.Status != 0),
            Methods = projects.Sum(static project => project.Methods),
            Exact = projects.Sum(static project => project.Exact),
            CompileErrors = projects.Sum(static project => project.CompileErrors),
            MissingReferences = projects.Sum(static project => project.MissingReferences),
            MissingInputs = projects.Sum(static project => project.MissingInputs),
            NonCallable = Merge(projects.Select(static project => project.NonCallable)),
            NonMethodExact = Merge(projects.Select(static project => project.NonMethodExact)),
            NonMethodLabels = Merge(projects.Select(static project => project.NonMethodLabels)),
            Labels = Merge(projects.Select(static project => project.Labels)),
            SoleBlockers = Merge(projects.Select(static project => project.SoleBlockers)),
            ProjectNames = [.. projects.Select(static project => project.Name)],
            LoadMs = projects.Sum(static project => project.LoadMs),
            DiagnosticsMs = projects.Sum(static project => project.DiagnosticsMs),
            ClassifyMs = projects.Sum(static project => project.ClassifyMs),
            SlowestMs = projects.Select(static project => project.SlowestMs).DefaultIfEmpty(0).Max(),
            SlowestMethod = projects.OrderByDescending(static project => project.SlowestMs).Select(static project => project.SlowestMethod).FirstOrDefault() ?? string.Empty,
            GeneratedSkipped = projects.Sum(static project => project.GeneratedSkipped),
            ErrorCodes = Merge(projects.Select(static project => project.ErrorCodes)),
            ErrorSamples = [.. projects.SelectMany(static project => project.ErrorSamples).Take(12)],
        };
    }

    private static ProjectSummary AuditProject(
        string id,
        ProjectDump dump,
        string auditDirectory,
        IDictionary<string, MetadataReference> references,
        ConcurrentDictionary<string, Lazy<MetadataReference>> sharedReferences,
        StreamWriter methods,
        StreamWriter others,
        ParallelOptions options)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(sharedReferences);
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(others);
        ArgumentNullException.ThrowIfNull(options);
        var cancellationToken = options.CancellationToken;
        var loadClock = Stopwatch.StartNew();
        var (compilation, missingReferences, missingInputs) = BuildCompilation(auditDirectory, dump, references, sharedReferences);
        var loadMs = loadClock.Elapsed.TotalMilliseconds;
        var diagnosticsClock = Stopwatch.StartNew();
        var errors = compilation.GetDiagnostics(cancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        var compileErrors = errors.Length;
        var errorCodes = errors.GroupBy(static diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ToImmutableSortedDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        // Two examples per code, so the report shows what is missing rather than only counts.
        var errorSamples = errors.GroupBy(static diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .SelectMany(static group => group.Take(2))
            .Select(static diagnostic => DescribeDiagnostic(diagnostic))
            .ToImmutableArray();
        var generatedSkipped = 0;
        var diagnosticsMs = diagnosticsClock.Elapsed.TotalMilliseconds;
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        var soleBlockers = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonCallable = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonMethodExact = new Dictionary<string, int>(StringComparer.Ordinal);
        var nonMethodLabels = new Dictionary<string, int>(StringComparer.Ordinal);
        var methodCount = 0;
        var exactCount = 0;
        var classifyMs = 0.0;
        var slowestMs = 0.0;
        var slowestMethod = string.Empty;
        // The files of a project are classified side by side, and their results are then
        // added in the order of the files, so the report does not depend on which finished first.
        // The longest files start first, so a project does not end waiting for one of them.
        var trees = compilation.SyntaxTrees;
        var files = new FileResult?[trees.Length];
        Parallel.ForEach(Partitioner.Create(Enumerable.Range(0, trees.Length).OrderByDescending(index => trees[index].Length),
                EnumerablePartitionerOptions.NoBuffering), options,
            index => files[index] = AuditFile(id, dump, compilation, trees[index], cancellationToken));
        foreach (var file in files)
        {
            if (file == null)
            {
                generatedSkipped++;
                continue;
            }

            foreach (var (kind, count) in file.NonCallable)
            {
                nonCallable[kind] = nonCallable.GetValueOrDefault(kind) + count;
            }

            foreach (var (record, elapsedMs) in file.Others)
            {
                classifyMs += elapsedMs;
                others.WriteLine(JsonSerializer.Serialize(record));
                if (record.Exact)
                {
                    nonMethodExact[record.Kind!] = nonMethodExact.GetValueOrDefault(record.Kind!) + 1;
                    continue;
                }

                foreach (var label in record.Labels)
                {
                    nonMethodLabels[label] = nonMethodLabels.GetValueOrDefault(label) + 1;
                }
            }

            foreach (var (record, elapsedMs) in file.Methods)
            {
                methodCount++;
                classifyMs += elapsedMs;
                if (elapsedMs > slowestMs)
                {
                    slowestMs = elapsedMs;
                    slowestMethod = $"{record.File}:{record.Method}";
                }

                if (record.Exact)
                {
                    exactCount++;
                }

                foreach (var label in record.Labels)
                {
                    labels[label] = labels.GetValueOrDefault(label) + 1;
                }

                if (record.Labels.Length == 1 && !record.Exact)
                {
                    soleBlockers[record.Labels[0]] = soleBlockers.GetValueOrDefault(record.Labels[0]) + 1;
                }

                methods.WriteLine(JsonSerializer.Serialize(record));
            }
        }

        return new ProjectSummary
        {
            Name = dump.DisplayName,
            Methods = methodCount,
            Exact = exactCount,
            CompileErrors = compileErrors,
            MissingReferences = missingReferences,
            MissingInputs = missingInputs,
            NonCallable = nonCallable.ToImmutableSortedDictionary(StringComparer.Ordinal),
            NonMethodExact = nonMethodExact.ToImmutableSortedDictionary(StringComparer.Ordinal),
            NonMethodLabels = nonMethodLabels.ToImmutableSortedDictionary(StringComparer.Ordinal),
            Labels = labels.ToImmutableSortedDictionary(StringComparer.Ordinal),
            SoleBlockers = soleBlockers.ToImmutableSortedDictionary(StringComparer.Ordinal),
            LoadMs = loadMs,
            DiagnosticsMs = diagnosticsMs,
            ClassifyMs = classifyMs,
            SlowestMs = slowestMs,
            SlowestMethod = slowestMethod,
            GeneratedSkipped = generatedSkipped,
            ErrorCodes = errorCodes,
            ErrorSamples = errorSamples,
        };
    }

    // The entries of one file, or null when it is generated.
    private static FileResult? AuditFile(
        string id, ProjectDump dump, CSharpCompilation compilation, SyntaxTree tree, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Generated code is not authored code, and generated migrations are half of
        // the classification time in the first pass; it is counted, not classified.
        if (IsGenerated(compilation, tree, cancellationToken))
        {
            return null;
        }

        var file = new FileResult();
        var treeRoot = tree.GetRoot(cancellationToken);
        var entries = new List<(SyntaxNode Node, string Kind)>();
        var declarations = new List<MethodDeclarationSyntax>();
        foreach (var node in treeRoot.DescendantNodes())
        {
            if (BlockerCensus.NonCallableKind(node) is { } kind)
            {
                file.NonCallable[kind] = file.NonCallable.GetValueOrDefault(kind) + 1;
                entries.Add((node, kind));
            }
            else if (node is MethodDeclarationSyntax declaration)
            {
                declarations.Add(declaration);
            }
        }

        // Non-method callables go through the same classifier, but their
        // results stay apart from the method totals and labels.
        var relativePath = RelativePath(tree.FilePath);
        file.Others.EnsureCapacity(entries.Count);
        file.Methods.EnsureCapacity(declarations.Count);
        using var budget = new MethodTimeBudget(cancellationToken);
        foreach (var (node, kind) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entryClock = Stopwatch.StartNew();
            var entryFound = Classify(compilation, node, budget, cancellationToken, out var entryDetail);
            var entryMs = entryClock.Elapsed.TotalMilliseconds;
            file.Others.Add((new MethodRecord
            {
                Repository = id,
                Project = dump.DisplayName,
                File = relativePath,
                Line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                Kind = kind,
                Exact = entryFound is [BlockerCensus.Exact],
                Labels = entryFound,
                Milliseconds = Math.Round(entryMs, 1, MidpointRounding.AwayFromZero),
                Detail = entryDetail,
            }, entryMs));
        }

        foreach (var declaration in declarations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var classifyClock = Stopwatch.StartNew();
            var found = Classify(compilation, declaration, budget, cancellationToken, out var detail);
            var elapsedMs = classifyClock.Elapsed.TotalMilliseconds;
            file.Methods.Add((new MethodRecord
            {
                Repository = id,
                Project = dump.DisplayName,
                File = relativePath,
                Line = declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                Method = declaration.Identifier.ValueText,
                Exact = found is [BlockerCensus.Exact],
                Labels = found,
                Milliseconds = Math.Round(elapsedMs, 1, MidpointRounding.AwayFromZero),
                Detail = detail,
            }, elapsedMs));
        }

        return file;
    }

    private static string DescribeDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var location = diagnostic.Location.IsInSource
            ? $"{RelativePath(diagnostic.Location.SourceTree!.FilePath)}:{diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1}"
            : "(no source location)";
        return $"{diagnostic.Id} {location}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}";
    }

    // A `generated_code` setting in the project's analyzer config decides first.
    internal static bool IsGenerated(Compilation compilation, SyntaxTree tree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(tree);
        return compilation.Options.SyntaxTreeOptionsProvider?.IsGenerated(tree, cancellationToken) switch
        {
            GeneratedKind.MarkedGenerated => true,
            GeneratedKind.NotGenerated => false,
            _ => IsGenerated(tree),
        };
    }

    // Generated code: audit-captured generator output, files the compiler marks
    // as generated, or files named by common generators and EF Core tooling.
    internal static bool IsGenerated(SyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var path = tree.FilePath.Replace('\\', '/');
        if (path.StartsWith("/audit-out/generated/", StringComparison.Ordinal) ||
            path.EndsWith(".g.cs", StringComparison.Ordinal) ||
            path.EndsWith(".Designer.cs", StringComparison.Ordinal) ||
            path.EndsWith("Snapshot.cs", StringComparison.Ordinal) ||
            path.Contains("/Migrations/", StringComparison.Ordinal))
        {
            return true;
        }

        var text = tree.GetText();
        var prefix = text.ToString(new TextSpan(0, Math.Min(400, text.Length)));
        return prefix.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase);
    }

    // Cancellation is cooperative. A classifier that does not poll the token can finish
    // after the limit; its labels are then not a result within the limit, so the method
    // is recorded as a timeout, the same as a cancelled one.
    internal static ImmutableArray<string> WithinTimeLimit(
        ImmutableArray<string> /* SPINT001: all values valid - labels are returned unchanged when the method finished within the limit */ labels,
        TimeSpan /* SPINT001: all values valid - every duration is compared with the limit */ elapsed)
    {
        return elapsed > MethodTimeLimit ? TimeoutLabels() : labels;
    }

    private static ImmutableArray<string> TimeoutLabels()
    {
        return [$"AuditTimeout: {MethodTimeLimit.TotalSeconds:F0}s"];
    }

    // The audit compiles C# sources. An F# or Visual Basic project's inputs are not C#,
    // so the project is reported as not audited rather than compiled as C#.
    internal static bool IsCSharpProject(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        return projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnsupportedSource(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Path.GetExtension(path).ToUpperInvariant() is ".GS" or ".FS" or ".FSI" or ".FSX" or ".VB";
    }

    // Reuses one CancellationTokenSource per file across all entries, avoiding
    // allocating a linked CTS and parent-token registration on every method.
    private sealed class MethodTimeBudget : IDisposable
    {
        private readonly CancellationToken _outer;
        private CancellationTokenSource _cts;
        private CancellationTokenRegistration _registration;

        internal MethodTimeBudget(CancellationToken outer)
        {
            _outer = outer;
            _cts = new CancellationTokenSource();
            _registration = outer.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _cts);
        }

        internal CancellationToken Begin(TimeSpan limit)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
            _cts.CancelAfter(limit);
            return _cts.Token;
        }

        internal void End()
        {
            if (!_cts.TryReset())
            {
                _registration.Dispose();
                _cts.Dispose();
                _cts = new CancellationTokenSource();
                _registration = _outer.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _cts);
            }
        }

        public void Dispose()
        {
            _registration.Dispose();
            _cts.Dispose();
        }
    }

    // The analyzer's verdict for one method, as the census names it. An exception
    // is itself an audit finding, so it is recorded as a label rather than aborting.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An analyzer exception on one method is an audit finding; the audit records it and continues.")]
    private static ImmutableArray<string> Classify(
        CSharpCompilation compilation, SyntaxNode declaration, MethodTimeBudget budget, CancellationToken cancellationToken, out string? detail)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        detail = null;
        var token = budget.Begin(MethodTimeLimit);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var labels = BlockerCensus.Blockers(compilation, declaration, token);
            return WithinTimeLimit(labels, Stopwatch.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TimeoutLabels();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The first lines of the exception and its frames show where the analyzer failed.
            var text = exception.ToString();
            detail = text.Length > 1500 ? text[..1500] : text;
            return [$"AnalyzerException: {exception.GetType().Name}"];
        }
        finally
        {
            budget.End();
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The metadata of a reference backs the cached reference for the rest of the audit.")]
    internal static (CSharpCompilation Compilation, int MissingReferences, int MissingInputs) BuildCompilation(
        string auditDirectory,
        ProjectDump dump,
        IDictionary<string, MetadataReference> references,
        ConcurrentDictionary<string, Lazy<MetadataReference>>? sharedReferences = null)
    {
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(references);
        var parseOptions = new CSharpParseOptions(
            languageVersion: ParseLanguageVersion(dump.LanguageVersion),
            documentationMode: DocumentationMode.None,
            preprocessorSymbols: dump.Defines)
            .WithFeatures(dump.Features);
        // A compile input the copy step did not capture is counted, not silently dropped.
        var missingInputs = 0;
        var compileCount = dump.Compile.Count;
        var treeBuilder = ImmutableArray.CreateBuilder<SyntaxTree>(compileCount);
        for (var index = 0; index < compileCount; index++)
        {
            var path = dump.Compile[index];
            var file = HashedPath(auditDirectory, "files", path);
            if (TryParseSourceFile(file, path, parseOptions) is { } tree)
            {
                treeBuilder.Add(tree);
            }
            else
            {
                missingInputs++;
            }
        }

        var missing = 0;
        var metadata = ImmutableArray.CreateBuilder<MetadataReference>(dump.References.Count + 2);
        for (var index = 0; index < dump.References.Count; index++)
        {
            var path = dump.References[index];
            var file = HashedPath(auditDirectory, "refs", path);
            MetadataReference? reference;
            if (sharedReferences != null && IsSharedPackageReferencePath(path))
            {
                if (sharedReferences.TryGetValue(path, out var sharedEntry))
                {
                    reference = sharedEntry.Value;
                }
                else if (!File.Exists(file))
                {
                    missing++;
                    continue;
                }
                else
                {
                    var created = new Lazy<MetadataReference>(
                        () => AssemblyMetadata.CreateFromFile(file).GetReference(filePath: path),
                        LazyThreadSafetyMode.ExecutionAndPublication);
                    reference = sharedReferences.GetOrAdd(path, created).Value;
                }
            }
            else if (!references.TryGetValue(file, out reference))
            {
                if (!File.Exists(file))
                {
                    missing++;
                    continue;
                }

                // The copy is named by a hash of the path, so the reference family of a framework assembly, which the API specs read from the path
                // (the reference pack, the shared runtime), is recovered from the path the build recorded.
                reference = AssemblyMetadata.CreateFromFile(file).GetReference(filePath: path);
                references[file] = reference;
            }

            var aliases = dump.ReferenceAliases.Count == 0 ? [] : dump.ReferenceAliases[index];
            metadata.Add(aliases.IsDefaultOrEmpty ? reference : reference.WithAliases(aliases));
        }

        // The contract binder resolves SharpProof's own attributes from the compilation
        // and only trusts the build that is running the analyzer, so the audit must
        // reference that same netstandard2.0 assembly for the contract API to exist.
        metadata.Add(ContractAttributesReference());
        // SharpProof.Attributes targets netstandard2.0. Older .NET Framework
        // and .NET Standard compilations can need its type forwards resolved
        // even when their own source never referenced netstandard. Keep the
        // facade out of the global namespace and use an otherwise unused alias.
        var frameworkTarget = IsFrameworkTarget(dump.TargetFramework);
        if ((frameworkTarget || IsEarlyNetStandardTarget(dump.TargetFramework)) && !metadata.Any(IsNetStandardReference))
        {
            var facade = frameworkTarget ? FrameworkFacade.Value : RuntimeFacade.Value;
            metadata.Add(facade.WithAliases([UnusedFrameworkFacadeAlias(treeBuilder, metadata)]));
        }
        // NoWarn lists numbers (1591) while compiler diagnostics are named (CS1591).
        var suppressed = dump.NoWarn.ToImmutableDictionary(
            code => code.All(char.IsDigit) ? "CS" + code : code,
            static _ => ReportDiagnostic.Suppress,
            StringComparer.Ordinal);
        var options = new CSharpCompilationOptions(
            OutputKindOf(dump.OutputType),
            allowUnsafe: dump.AllowUnsafe,
            checkOverflow: dump.CheckOverflow,
            nullableContextOptions: dump.Nullable,
            // Match csc's default binding policy, including portable references
            // to retargetable mscorlib in .NET Framework builds.
            assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default)
            .WithSpecificDiagnosticOptions(suppressed);
        // Analyzer config files set per-file severities and mark generated code.
        var configs = new List<AnalyzerConfig>();
        foreach (var path in dump.AnalyzerConfigs)
        {
            var file = HashedPath(auditDirectory, "files", path);
            if (!File.Exists(file))
            {
                missingInputs++;
                continue;
            }

            configs.Add(AnalyzerConfig.Parse(File.ReadAllText(file), path));
        }

        if (configs.Count > 0)
        {
            options = options.WithSyntaxTreeOptionsProvider(new AuditTreeOptions(AnalyzerConfigSet.Create(configs)));
        }
        // An executable names its entry point, so the compiler does not have to find a single Main.
        if (dump.StartupObject.Length > 0)
        {
            options = options.WithMainTypeName(dump.StartupObject);
        }
        // Friend access is granted by strong-named identity, so the audit compiles under the
        // project's own assembly name and carries the project's public key. Public signing
        // needs only the public part of the key and no signing support, which the audit host
        // (Linux) does not have. The key is copied with the inputs; a key the dump names but
        // the audit lacks is counted as a missing input rather than compiled unsigned.
        if (dump.KeyFile.Length > 0)
        {
            var keyFile = HashedPath(auditDirectory, "files", dump.KeyFile);
            if (File.Exists(keyFile))
            {
                options = options.WithPublicSign(true).WithCryptoKeyFile(keyFile);
            }
            else
            {
                missingInputs++;
            }
        }

        return (CSharpCompilation.Create(dump.AssemblyName, treeBuilder.ToImmutable(), metadata.ToImmutable(), options), missing, missingInputs);
    }

    private static SyntaxTree? TryParseSourceFile(string file, string logicalPath, CSharpParseOptions parseOptions)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var text = SourceText.From(stream, Utf8, canBeEmbedded: false);
            return CSharpSyntaxTree.ParseText(text, parseOptions, path: logicalPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // Immutable SDK reference pack, shared runtime, and NuGet package paths hold
    // identical binaries across repositories and can share one MetadataReference.
    private static bool IsSharedPackageReferencePath(string path)
    {
        return path.Contains("/packs/", StringComparison.Ordinal) ||
            path.Contains("/.nuget/packages/", StringComparison.Ordinal) ||
            path.Contains("/shared/Microsoft.", StringComparison.Ordinal);
    }

    internal static bool IsFrameworkTarget(string targetFramework)
    {
        ArgumentNullException.ThrowIfNull(targetFramework);
        if (!targetFramework.StartsWith("net", StringComparison.OrdinalIgnoreCase))
        { return false; }
        var digits = targetFramework.AsSpan(3);
        if (digits.Length is not (2 or 3) || digits[0] is not ('2' or '3' or '4'))
        { return false; }
        foreach (var digit in digits)
        {
            if (!char.IsAsciiDigit(digit))
            { return false; }
        }
        return true;
    }

    internal static bool IsEarlyNetStandardTarget(string targetFramework)
    {
        ArgumentNullException.ThrowIfNull(targetFramework);
        const string prefix = "netstandard1.";
        return targetFramework.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            targetFramework.Length == prefix.Length + 1 && targetFramework[^1] is >= '0' and <= '6';
    }

    private static bool IsNetStandardReference(MetadataReference reference)
    {
        if (reference is not PortableExecutableReference portable || portable.GetMetadata() is not AssemblyMetadata assembly ||
            assembly.GetModules() is not { Length: > 0 } modules)
        { return false; }
        var reader = modules[0].GetMetadataReader();
        return reader.IsAssembly && reader.GetString(reader.GetAssemblyDefinition().Name) == "netstandard";
    }

    private static string UnusedFrameworkFacadeAlias(IEnumerable<SyntaxTree> trees, IEnumerable<MetadataReference> references)
    {
        var used = references.SelectMany(static reference => reference.Properties.Aliases).ToHashSet(StringComparer.Ordinal);
        foreach (var tree in trees)
        {
            // Extern aliases occur only at compilation-unit or namespace scope.
            foreach (var directive in tree.GetRoot().DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<ExternAliasDirectiveSyntax>())
            { used.Add(directive.Identifier.ValueText); }
        }
        var candidate = FrameworkFacadeAlias;
        for (var suffix = 1; used.Contains(candidate); suffix++)
        { candidate = FrameworkFacadeAlias + suffix.ToString(CultureInfo.InvariantCulture); }
        return candidate;
    }

    private static PortableExecutableReference CreateFrameworkFacade()
    { return CreateFacade("SharpProof.Gates.Audit.NetStandardFacade"); }

    private static PortableExecutableReference CreateRuntimeFacade()
    { return CreateFacade("SharpProof.Gates.Audit.NetStandardRuntimeFacade"); }

    private static PortableExecutableReference CreateFacade(string resourceName)
    {
        using var stream = typeof(OssAudit).Assembly.GetManifestResourceStream(resourceName) ??
            throw new InvalidOperationException("The audit netstandard facade is missing: " + resourceName);
        using var image = new MemoryStream();
        stream.CopyTo(image);
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    private static PortableExecutableReference CreateContractAttributes()
    { return CreateFacade("SharpProof.Gates.Audit.NetStandardContractAttributes"); }

    // The analyzer's own netstandard2.0 contract attributes, loaded once per repository.
    internal static MetadataReference ContractAttributesReference()
    {
        return ContractAttributes.Value;
    }

    // The language version is recorded as the MSBuild LangVersion value: a number such as
    // "13" or "7.3", or a keyword such as "latest", "preview" or "default". The compiler's
    // own parser reads every form MSBuild writes. A value it does not recognize is never
    // replaced by a default; the caller reports the project as not audited.
    private static LanguageVersion ParseLanguageVersion(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return LanguageVersionFacts.TryParse(value, out var version)
            ? version
            : throw new NotSupportedException($"The audit compiler does not support language version '{value}'.");
    }

    private static bool IsProductProject(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        return !projectPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => NonProductSegment.IsMatch(segment));
    }

    private static string HashedPath(string auditDirectory, string folder, string path)
    {
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(path);
        Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        var maxByteCount = Encoding.UTF8.GetMaxByteCount(path.Length);
        if (maxByteCount <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxByteCount];
            var written = Encoding.UTF8.GetBytes(path.AsSpan(), utf8);
            SHA256.HashData(utf8[..written], hashBytes);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(path), hashBytes);
        }

        return Path.Combine(auditDirectory, folder, Convert.ToHexStringLower(hashBytes));
    }

    // The compiler sees the inputs under the build's root; the report names them
    // relative to the repository's checkout.
    private static string RelativePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        const string prefix = "/work/src/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }

    internal static ProjectDump ReadDump(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var dump = new ProjectDump { LanguageVersion = "default" };
        var defines = string.Empty;
        var noWarn = string.Empty;
        var features = string.Empty;
        var interceptors = string.Empty;
        var interceptorsPreview = string.Empty;
        var nullable = string.Empty;
        var unsafeText = string.Empty;
        var checkedText = string.Empty;
        var compile = new List<string>();
        var analyzerConfigs = new List<string>();
        var references = new List<string>();
        var referenceAliases = new List<ImmutableArray<string>>();
        var hasReferenceAliases = false;
        string? listKey = null;
        foreach (var line in File.ReadLines(path))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0)
            {
                // MSBuild writes long NoWarn and DefineConstants lists across several lines, and the
                // continuation lines carry no key. Join each one to the list it continues.
                var continuation = line.Trim();
                if (continuation.Length == 0)
                {
                    continue;
                }

                switch (listKey)
                {
                    case "NOWARN":
                        noWarn += continuation;
                        break;
                    case "DEFINES":
                        defines += continuation;
                        break;
                    default:
                        throw new InvalidDataException($"Audit dump {path} has a line with no key outside a list: {line}");
                }

                continue;
            }

            var key = line[..separator];
            var value = line[(separator + 1)..];
            listKey = key;
            switch (key)
            {
                case "PROJECT":
                    dump.Project = value;
                    break;
                case "TFM":
                    dump.TargetFramework = value;
                    break;
                case "ASSEMBLY":
                    dump.AssemblyName = value;
                    break;
                case "KEYFILE":
                    dump.KeyFile = value;
                    break;
                case "LANG":
                    // An empty LangVersion is the compiler's default.
                    dump.LanguageVersion = value.Length == 0 ? "default" : value;
                    break;
                case "NULLABLE":
                    nullable = value;
                    break;
                case "UNSAFE":
                    unsafeText = value;
                    break;
                case "CHECKED":
                    checkedText = value;
                    break;
                case "DEFINES":
                    defines = value;
                    break;
                case "NOWARN":
                    noWarn = value;
                    break;
                case "OUTPUT":
                    dump.OutputType = value;
                    break;
                case "STARTUP":
                    dump.StartupObject = value;
                    break;
                case "FEATURES":
                    features = value;
                    break;
                case "INTERCEPTORS":
                    interceptors = value;
                    break;
                case "INTERCEPTORSPREVIEW":
                    interceptorsPreview = value;
                    break;
                case "COMPILE":
                    compile.Add(value);
                    break;
                case "CONFIG":
                    analyzerConfigs.Add(value);
                    break;
                case "REF":
                    references.Add(value);
                    break;
                case "REFERENCEALIASES":
                    if (value != "1" || hasReferenceAliases)
                    { throw new InvalidDataException($"Audit dump {path} has an invalid reference-alias marker."); }
                    hasReferenceAliases = true;
                    break;
                case "REFALIAS":
                    referenceAliases.Add([.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]);
                    break;
            }
        }

        dump.Defines = [.. defines.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        dump.NoWarn = [.. noWarn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        dump.Features = ParseFeatures(features, interceptors, interceptorsPreview);
        dump.AllowUnsafe = string.Equals(unsafeText, "true", StringComparison.OrdinalIgnoreCase);
        dump.CheckOverflow = string.Equals(checkedText, "true", StringComparison.OrdinalIgnoreCase);
        dump.Nullable = nullable.ToUpperInvariant() switch
        {
            "ENABLE" => NullableContextOptions.Enable,
            "ANNOTATIONS" => NullableContextOptions.Annotations,
            "WARNINGS" => NullableContextOptions.Warnings,
            _ => NullableContextOptions.Disable,
        };
        dump.Compile = compile;
        dump.AnalyzerConfigs = analyzerConfigs;
        if ((!hasReferenceAliases && referenceAliases.Count != 0) ||
            (hasReferenceAliases && referenceAliases.Count != references.Count))
        { throw new InvalidDataException($"Audit dump {path} has an incomplete reference-alias list."); }
        dump.References = references;
        dump.ReferenceAliases = referenceAliases;
        // Dumps from before the ASSEMBLY line named the compilation after the project file.
        if (dump.AssemblyName.Length == 0)
        {
            dump.AssemblyName = dump.Name;
        }

        return dump;
    }

    // Reads MSBuild's Features property, a comma-separated list of key or key=value entries, and
    // the Interceptors namespace properties, which the SDK passes as their own compiler features.
    internal static ImmutableArray<KeyValuePair<string, string>> ParseFeatures(
        string features, string interceptors, string interceptorsPreview)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(interceptors);
        ArgumentNullException.ThrowIfNull(interceptorsPreview);
        var builder = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        foreach (var entry in features.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = entry.IndexOf('=', StringComparison.Ordinal);
            builder.Add(separator < 0
                ? new KeyValuePair<string, string>(entry, string.Empty)
                : new KeyValuePair<string, string>(entry[..separator], entry[(separator + 1)..]));
        }

        // The namespace lists are ';'-separated in the compiler, and the dump writes them with ','
        // and a leading comma when the property starts with whitespace. Empty entries are dropped.
        // Generators such as the ASP.NET Core request-delegate generator list their namespaces only as
        // preview. The compiler still requires them under InterceptorsNamespaces, so both lists feed it.
        AddNamespaceFeature(builder, "InterceptorsNamespaces", interceptors + "," + interceptorsPreview);
        AddNamespaceFeature(builder, "InterceptorsPreviewNamespaces", interceptorsPreview);

        return builder.ToImmutable();
    }

    private static void AddNamespaceFeature(ImmutableArray<KeyValuePair<string, string>>.Builder builder, string feature, string namespaces)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(namespaces);
        var entries = namespaces.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length > 0)
        {
            builder.Add(new KeyValuePair<string, string>(feature, string.Join(';', entries)));
        }
    }

    // The compilation kind the project builds, so an executable compiles as a console application.
    internal static OutputKind OutputKindOf(string outputType)
    {
        ArgumentNullException.ThrowIfNull(outputType);
        if (outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase))
        {
            return OutputKind.ConsoleApplication;
        }

        if (outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase))
        {
            return OutputKind.WindowsApplication;
        }

        return outputType.Equals("Module", StringComparison.OrdinalIgnoreCase)
            ? OutputKind.NetModule : OutputKind.DynamicallyLinkedLibrary;
    }

    private static ImmutableArray<BuildStatus> ReadBuildStatus(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return [];
        }

        return [.. File.ReadLines(path).Select(static line => line.Split('\t'))
            .Where(static parts => parts.Length == 2)
            .Select(static parts => new BuildStatus
            {
                Target = parts[0],
                Status = int.Parse(parts[1], CultureInfo.InvariantCulture),
            })];
    }

    private static ImmutableSortedDictionary<string, int> Merge(IEnumerable<ImmutableSortedDictionary<string, int>> maps)
    {
        ArgumentNullException.ThrowIfNull(maps);
        return maps.SelectMany(static map => map)
            .GroupBy(static pair => pair.Key, StringComparer.Ordinal)
            .ToImmutableSortedDictionary(static group => group.Key, static group => group.Sum(static pair => pair.Value), StringComparer.Ordinal);
    }

    private static AggregateSummary Aggregate(IReadOnlyList<RepositorySummary> repositories)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        var labels = Merge(repositories.Select(static repository => repository.Labels));
        var families = labels.GroupBy(static pair => Family(pair.Key), StringComparer.Ordinal)
            .ToImmutableSortedDictionary(static group => group.Key, static group => group.Sum(static pair => pair.Value), StringComparer.Ordinal);
        return new AggregateSummary
        {
            Projects = repositories.Sum(static repository => repository.Projects),
            Methods = repositories.Sum(static repository => repository.Methods),
            Exact = repositories.Sum(static repository => repository.Exact),
            CompileErrors = repositories.Sum(static repository => repository.CompileErrors),
            MissingReferences = repositories.Sum(static repository => repository.MissingReferences),
            MissingInputs = repositories.Sum(static repository => repository.MissingInputs),
            FailedBuilds = repositories.Sum(static repository => repository.FailedBuilds),
            Families = families,
            Labels = labels,
            SoleBlockers = Merge(repositories.Select(static repository => repository.SoleBlockers)),
            NonCallable = Merge(repositories.Select(static repository => repository.NonCallable)),
            NonMethodExact = Merge(repositories.Select(static repository => repository.NonMethodExact)),
            NonMethodLabels = Merge(repositories.Select(static repository => repository.NonMethodLabels)),
            GeneratedSkipped = repositories.Sum(static repository => repository.GeneratedSkipped),
            UnauditedProjects = [.. repositories.SelectMany(static repository => repository.UnauditedProjects)],
            ErrorCodes = Merge(repositories.Select(static repository => repository.ErrorCodes)),
        };
    }

    // Groups a label by its reason family: the text before any colon or parenthesis.
    // A label that is only a parenthetical, such as "(lowers exactly)", is its own family.
    internal static string Family(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.StartsWith('('))
        {
            return label;
        }

        var end = label.IndexOfAny([':', '(']);
        return (end < 0 ? label : label[..end]).Trim();
    }

    internal static string RenderMarkdown(AuditSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var builder = new StringBuilder();
        _ = builder.AppendLine("# OSS audit summary").AppendLine();
        if (summary.OneFrameworkPerProject)
        {
            _ = builder.AppendLine("One target framework per project. These are not the corpus figures.").AppendLine();
        }

        _ = builder.AppendLine("| Repository | Projects | Methods | Exact | Not exact | Compile errors | Missing refs | Failed builds |");
        _ = builder.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var repository in summary.Repositories)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {repository.Id} | {repository.Projects} | {repository.Methods} | {repository.Exact} | {repository.Methods - repository.Exact} | {repository.CompileErrors} | {repository.MissingReferences} | {repository.FailedBuilds} |");
        }

        _ = builder.AppendLine().AppendLine("## Time (seconds)").AppendLine();
        _ = builder.AppendLine("| Repository | Load | Diagnostics | Classify | Slowest method (s) |");
        _ = builder.AppendLine("| --- | ---: | ---: | ---: | --- |");
        foreach (var repository in summary.Repositories)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {repository.Id} | {repository.LoadMs / 1000:F1} | {repository.DiagnosticsMs / 1000:F1} | {repository.ClassifyMs / 1000:F1} | {repository.SlowestMethod} ({repository.SlowestMs / 1000:F2}) |");
        }

        var total = summary.Total;
        _ = builder.AppendLine().AppendLine("## Totals").AppendLine();
        _ = builder.AppendLine(CultureInfo.InvariantCulture,
            $"Projects {total.Projects}, methods {total.Methods}, exact {total.Exact}, not exact {total.Methods - total.Exact}.");
        // The all-entry scope adds every non-method callable (constructors, accessors,
        // operators, conversions, local functions, lambdas, and the rest), each run
        // through the same classifier. The method line above is unchanged.
        var nonMethods = total.NonCallable.Values.Sum();
        var nonMethodExact = total.NonMethodExact.Values.Sum();
        _ = builder.AppendLine(CultureInfo.InvariantCulture,
            $"All entries (methods plus {nonMethods} non-method declarations): exact {total.Exact + nonMethodExact} of {total.Methods + nonMethods}, not exact {total.Methods + nonMethods - total.Exact - nonMethodExact}.");
        _ = builder.AppendLine().AppendLine("## Reason families (methods, by label)").AppendLine();
        foreach (var (family, count) in total.Families.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {family}: {count}");
        }

        _ = builder.AppendLine().AppendLine("## Sole blockers (methods blocked by only this reason)").AppendLine();
        foreach (var (label, count) in total.SoleBlockers.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal).Take(40))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {label}: {count}");
        }

        _ = builder.AppendLine().AppendLine("## Compile errors in the audit's own compilation (by diagnostic)").AppendLine();
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"Generated trees skipped (not classified): {total.GeneratedSkipped}.").AppendLine();
        foreach (var (code, count) in total.ErrorCodes.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal).Take(30))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {code}: {count}");
        }

        _ = builder.AppendLine().AppendLine("## Compile errors by repository and code").AppendLine();
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"Compile inputs not captured by the copy step (not compiled): {total.MissingInputs}.").AppendLine();
        foreach (var repository in summary.Repositories.Where(static repository => repository.ErrorCodes.Count > 0))
        {
            var codes = string.Join(", ", repository.ErrorCodes
                .OrderByDescending(static pair => pair.Value)
                .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => FormattableString.Invariant($"{pair.Key} {pair.Value}")));
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {repository.Id}: {codes}");
        }

        _ = builder.AppendLine().AppendLine("## Sample compile errors (first few per repository)").AppendLine();
        foreach (var repository in summary.Repositories.Where(static repository => repository.ErrorSamples.Length > 0))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"### {repository.Id}").AppendLine();
            foreach (var sample in repository.ErrorSamples.Take(4))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {sample}");
            }

            _ = builder.AppendLine();
        }

        _ = builder.AppendLine().AppendLine("## Projects not audited").AppendLine();
        if (total.UnauditedProjects.Length == 0)
        {
            _ = builder.AppendLine("None.");
        }

        foreach (var entry in total.UnauditedProjects)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {entry}");
        }

        _ = builder.AppendLine().AppendLine("## Non-method declarations (entries and exact, by kind)").AppendLine();
        foreach (var (kind, count) in total.NonCallable.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {kind}: {count} entries, {total.NonMethodExact.GetValueOrDefault(kind)} exact");
        }

        _ = builder.AppendLine().AppendLine("## Non-method reasons (not exact, by label)").AppendLine();
        foreach (var (label, count) in total.NonMethodLabels.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal).Take(40))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {label}: {count}");
        }

        return builder.ToString();
    }

    internal sealed class CorpusManifest
    {
        public IReadOnlyList<CorpusSource> Sources { get; init; } = [];
    }

    internal sealed class CorpusSource
    {
        public string Id { get; init; } = string.Empty;
    }

    // A repository's inputs as the audit plans them. Projects are audited in any order and joined
    // by Position. The repository's concurrent projects share References, each file loaded once or,
    // in a race, twice with one kept.
    private sealed class RepositoryPlan
    {
        public string Id { get; init; } = string.Empty;

        public string AuditDirectory { get; init; } = string.Empty;

        public ImmutableArray<BuildStatus> Builds { get; init; } = [];

        public int Skipped { get; set; }

        public int OtherFrameworks { get; set; }

        public List<string> Unaudited { get; } = [];

        public List<ProjectWork> Projects { get; } = [];

        public ConcurrentDictionary<string, MetadataReference> References { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ProjectWork
    {
        public int Repository { get; init; }

        public int Position { get; init; }

        public ProjectDump Dump { get; init; } = new();

        public string PartPath { get; init; } = string.Empty;

        public double Cost { get; set; }

        public ProjectSummary? Summary { get; set; }
    }

    internal sealed class ProjectDump
    {
        public string Project { get; set; } = string.Empty;

        public string Name => Path.GetFileNameWithoutExtension(Project);

        // A multi-targeted project is audited once per framework, so each framework is its own entry.
        public string DisplayName => TargetFramework.Length == 0 ? Name : $"{Name} [{TargetFramework}]";

        public string TargetFramework { get; set; } = string.Empty;

        // The compiled assembly name. Friend access matches it, so it is not the project file name.
        public string AssemblyName { get; set; } = string.Empty;

        // The strong-name key the project signs with, when it signs.
        public string KeyFile { get; set; } = string.Empty;

        public string LanguageVersion { get; set; } = "default";

        public ImmutableArray<string> Defines { get; set; } = [];

        public bool AllowUnsafe { get; set; }

        public bool CheckOverflow { get; set; }

        public NullableContextOptions Nullable { get; set; } = NullableContextOptions.Disable;

        public IReadOnlyList<string> Compile { get; set; } = [];

        // The .editorconfig and global analyzer config files the compiler read.
        public IReadOnlyList<string> AnalyzerConfigs { get; set; } = [];

        public IReadOnlyList<string> References { get; set; } = [];

        // Entries line up with References; an empty list means an older dump.
        public IReadOnlyList<ImmutableArray<string>> ReferenceAliases { get; set; } = [];

        // Diagnostic IDs the project suppresses (NoWarn), as MSBuild lists them.
        public ImmutableArray<string> NoWarn { get; set; } = [];

        // The project's OutputType (Exe, WinExe, Module or Library), as MSBuild names it.
        public string OutputType { get; set; } = string.Empty;

        // The project's StartupObject: the type whose Main is the entry point, when it names one.
        public string StartupObject { get; set; } = string.Empty;

        // Compiler features the project passes to the SDK compiler, as key and value pairs.
        public ImmutableArray<KeyValuePair<string, string>> Features { get; set; } = [];
    }

    private sealed class BuildStatus
    {
        public string Target { get; init; } = string.Empty;

        public int Status { get; init; }
    }

    private sealed class ProjectSummary
    {
        public string Name { get; init; } = string.Empty;

        public int Methods { get; init; }

        public int Exact { get; init; }

        public int CompileErrors { get; init; }

        public int MissingReferences { get; init; }

        public ImmutableSortedDictionary<string, int> NonCallable { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        // Non-method entries that lower exactly, by kind, and their reasons otherwise.
        public ImmutableSortedDictionary<string, int> NonMethodExact { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> NonMethodLabels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> Labels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> SoleBlockers { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public double LoadMs { get; init; }

        public double DiagnosticsMs { get; init; }

        public double ClassifyMs { get; init; }

        public double SlowestMs { get; init; }

        public string SlowestMethod { get; init; } = string.Empty;

        public int GeneratedSkipped { get; init; }

        public ImmutableSortedDictionary<string, int> ErrorCodes { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableArray<string> ErrorSamples { get; init; } = [];

        public int MissingInputs { get; init; }
    }

    internal sealed class RepositorySummary
    {
        public string Id { get; init; } = string.Empty;

        public int Projects { get; init; }

        public int SkippedNonProduct { get; init; }

        public ImmutableArray<string> UnauditedProjects { get; init; } = [];

        public int FailedBuilds { get; init; }

        public int Methods { get; init; }

        public int Exact { get; init; }

        public int CompileErrors { get; init; }

        public int MissingReferences { get; init; }

        public ImmutableSortedDictionary<string, int> NonCallable { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        // Non-method entries that lower exactly, by kind, and their reasons otherwise.
        public ImmutableSortedDictionary<string, int> NonMethodExact { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> NonMethodLabels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> Labels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> SoleBlockers { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableArray<string> ProjectNames { get; init; } = [];

        public double LoadMs { get; init; }

        public double DiagnosticsMs { get; init; }

        public double ClassifyMs { get; init; }

        public double SlowestMs { get; init; }

        public string SlowestMethod { get; init; } = string.Empty;

        public int GeneratedSkipped { get; init; }

        public ImmutableSortedDictionary<string, int> ErrorCodes { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableArray<string> ErrorSamples { get; init; } = [];

        public int MissingInputs { get; init; }
    }

    internal sealed class AggregateSummary
    {
        public ImmutableArray<string> UnauditedProjects { get; init; } = [];

        public int Projects { get; init; }

        public int Methods { get; init; }

        public int Exact { get; init; }

        public int CompileErrors { get; init; }

        public int MissingReferences { get; init; }

        public int FailedBuilds { get; init; }

        public ImmutableSortedDictionary<string, int> Families { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> Labels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> SoleBlockers { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> NonCallable { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        // Non-method entries that lower exactly, by kind, and their reasons otherwise.
        public ImmutableSortedDictionary<string, int> NonMethodExact { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public ImmutableSortedDictionary<string, int> NonMethodLabels { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public int GeneratedSkipped { get; init; }

        public ImmutableSortedDictionary<string, int> ErrorCodes { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

        public int MissingInputs { get; init; }
    }

    internal sealed class AuditSummary
    {
        public IReadOnlyList<RepositorySummary> Repositories { get; init; } = [];

        public AggregateSummary Total { get; init; } = new();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool OneFrameworkPerProject { get; init; }
    }

    private sealed class FileResult
    {
        public Dictionary<string, int> NonCallable { get; } = new(StringComparer.Ordinal);

        public List<(MethodRecord Record, double ElapsedMs)> Others { get; } = [];

        public List<(MethodRecord Record, double ElapsedMs)> Methods { get; } = [];
    }

    private sealed class MethodRecord
    {
        public string Repository { get; init; } = string.Empty;

        public string Project { get; init; } = string.Empty;

        public string File { get; init; } = string.Empty;

        public int Line { get; init; }

        public string Method { get; init; } = string.Empty;

        // The kind of a non-method entry; a method record has none.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Kind { get; init; }

        public bool Exact { get; init; }

        public ImmutableArray<string> Labels { get; init; } = [];

        public double Milliseconds { get; init; }

        public string? Detail { get; init; }
    }
}
