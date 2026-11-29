using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    // product code. The oss-corpus audit step applies the same rule when it copies
    // inputs, so the two cannot disagree.
    private static readonly Regex NonProductDirectory = new(
        @"(^|/)(tests?|benchmarks?|samples?|examples?|demos?|docs?)(/|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex NonProductName = new(
        @"(^|\.)(tests?|unittests?|integrationtests?|benchmarks?|samples?|demos?|examples?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    // Classification of one method is cancelled after this long and recorded as a
    // finding. A per-repository timeout would discard a whole repository over a few
    // methods; the per-method limit keeps every other result.
    private static readonly TimeSpan MethodTimeLimit = TimeSpan.FromSeconds(10);

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    internal static async Task<int> RunAsync(
        string root, IReadOnlyList<string> sourceIds, RepositoryLogger log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(log);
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
        var reportRoot = Path.Combine(root, "artifacts", "oss-audit-report");
        _ = Directory.CreateDirectory(reportRoot);
        var repositories = new List<RepositorySummary>();
        using (var methods = new StreamWriter(Path.Combine(reportRoot, "methods.jsonl"), append: false, Utf8))
        {
            foreach (var id in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var summary = AuditRepository(id, Path.Combine(auditRoot, id), methods, log, cancellationToken);
                repositories.Add(summary);
                log.Info($"{id}: {summary.Methods} methods in {summary.Projects} projects, {summary.Exact} exact, " +
                    $"{summary.Methods - summary.Exact} not exact, {summary.CompileErrors} compile errors.");
            }
        }

        var report = new AuditSummary { Repositories = repositories, Total = Aggregate(repositories) };
        await File.WriteAllTextAsync(Path.Combine(reportRoot, "summary.json"),
            JsonSerializer.Serialize(report, WriteOptions), Utf8, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(reportRoot, "summary.md"),
            RenderMarkdown(report), Utf8, cancellationToken).ConfigureAwait(false);
        log.Info("Wrote artifacts/oss-audit-report: methods.jsonl, summary.json, summary.md.");
        return 0;
    }

    private static RepositorySummary AuditRepository(
        string id, string auditDirectory, StreamWriter methods, RepositoryLogger log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(log);
        var projectsDirectory = Path.Combine(auditDirectory, "projects");
        var builds = ReadBuildStatus(Path.Combine(auditDirectory, "build-status.txt"));
        var projects = new List<ProjectSummary>();
        var skipped = 0;
        // Projects of one repository reference the same assemblies; each is loaded once.
        var references = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        if (Directory.Exists(projectsDirectory))
        {
            foreach (var dumpPath in Directory.GetFiles(projectsDirectory, "*.txt").Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dump = ReadDump(dumpPath);
                if (!IsProductProject(dump.Project))
                {
                    skipped++;
                    continue;
                }

                var project = AuditProject(id, dump, auditDirectory, references, methods, cancellationToken);
                projects.Add(project);
                // Progress per project: a repository can take many minutes.
                log.Info($"  {id} / {project.Name}: {project.Methods} methods, {project.Exact} exact, " +
                    $"{project.GeneratedSkipped} generated trees skipped, {project.LoadMs / 1000:F1}s load, {project.ClassifyMs / 1000:F1}s classify.");
            }
        }

        return new RepositorySummary
        {
            Id = id,
            Projects = projects.Count,
            SkippedNonProduct = skipped,
            FailedBuilds = builds.Count(static build => build.Status != 0),
            Methods = projects.Sum(static project => project.Methods),
            Exact = projects.Sum(static project => project.Exact),
            CompileErrors = projects.Sum(static project => project.CompileErrors),
            MissingReferences = projects.Sum(static project => project.MissingReferences),
            NonCallable = Merge(projects.Select(static project => project.NonCallable)),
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
        Dictionary<string, MetadataReference> references,
        StreamWriter methods,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(methods);
        var loadClock = Stopwatch.StartNew();
        var (compilation, missingReferences) = BuildCompilation(auditDirectory, dump, references);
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
        var methodCount = 0;
        var exactCount = 0;
        var classifyMs = 0.0;
        var slowestMs = 0.0;
        var slowestMethod = string.Empty;
        foreach (var tree in compilation.SyntaxTrees)
        {
            // Generated code is not authored code, and generated migrations are half of
            // the classification time in the first pass; it is counted, not classified.
            if (IsGenerated(tree))
            {
                generatedSkipped++;
                continue;
            }

            var treeRoot = tree.GetRoot(cancellationToken);
            foreach (var node in treeRoot.DescendantNodes())
            {
                if (NonCallableKind(node) is { } kind)
                {
                    nonCallable[kind] = nonCallable.GetValueOrDefault(kind) + 1;
                }
            }

            foreach (var declaration in treeRoot.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                methodCount++;
                var classifyClock = Stopwatch.StartNew();
                var found = Classify(compilation, declaration, cancellationToken, out var detail);
                var elapsedMs = classifyClock.Elapsed.TotalMilliseconds;
                classifyMs += elapsedMs;
                var methodName = $"{RelativePath(tree.FilePath)}:{declaration.Identifier.ValueText}";
                if (elapsedMs > slowestMs)
                {
                    slowestMs = elapsedMs;
                    slowestMethod = methodName;
                }

                var isExact = found is [BlockerCensus.Exact];
                if (isExact)
                {
                    exactCount++;
                }

                foreach (var label in found)
                {
                    labels[label] = labels.GetValueOrDefault(label) + 1;
                }

                if (found.Length == 1 && !isExact)
                {
                    soleBlockers[found[0]] = soleBlockers.GetValueOrDefault(found[0]) + 1;
                }

                var record = new MethodRecord
                {
                    Repository = id,
                    Project = dump.Name,
                    File = RelativePath(tree.FilePath),
                    Line = declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                    Method = declaration.Identifier.ValueText,
                    Exact = isExact,
                    Labels = found,
                    Milliseconds = Math.Round(elapsedMs, 1, MidpointRounding.AwayFromZero),
                    Detail = detail,
                };
                methods.WriteLine(JsonSerializer.Serialize(record));
            }
        }

        return new ProjectSummary
        {
            Name = dump.Name,
            Methods = methodCount,
            Exact = exactCount,
            CompileErrors = compileErrors,
            MissingReferences = missingReferences,
            NonCallable = nonCallable.ToImmutableSortedDictionary(StringComparer.Ordinal),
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

    private static string DescribeDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var location = diagnostic.Location.IsInSource
            ? $"{RelativePath(diagnostic.Location.SourceTree!.FilePath)}:{diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1}"
            : "(no source location)";
        return $"{diagnostic.Id} {location}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}";
    }

    // Generated code: a file the compiler marks as generated, or one the common
    // generators and EF Core tooling name. The leading comment is checked first.
    private static bool IsGenerated(SyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var path = tree.FilePath.Replace('\\', '/');
        if (path.EndsWith(".g.cs", StringComparison.Ordinal) ||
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

    // The analyzer's verdict for one method, as the census names it. An exception
    // is itself an audit finding, so it is recorded as a label rather than aborting.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An analyzer exception on one method is an audit finding; the audit records it and continues.")]
    private static ImmutableArray<string> Classify(
        CSharpCompilation compilation, MethodDeclarationSyntax declaration, CancellationToken cancellationToken, out string? detail)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        detail = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(MethodTimeLimit);
        try
        {
            return BlockerCensus.Blockers(compilation, declaration, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [$"AuditTimeout: {MethodTimeLimit.TotalSeconds:F0}s"];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The first lines of the exception and its frames show where the analyzer failed.
            var text = exception.ToString();
            detail = text.Length > 1500 ? text[..1500] : text;
            return [$"AnalyzerException: {exception.GetType().Name}"];
        }
    }

    private static (CSharpCompilation Compilation, int MissingReferences) BuildCompilation(
        string auditDirectory, ProjectDump dump, Dictionary<string, MetadataReference> references)
    {
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(references);
        var parseOptions = new CSharpParseOptions(
            languageVersion: ParseLanguageVersion(dump.LanguageVersion),
            preprocessorSymbols: dump.Defines);
        var trees = dump.Compile
            .Where(path => File.Exists(HashedPath(auditDirectory, "files", path)))
            .Select(path => CSharpSyntaxTree.ParseText(
                File.ReadAllText(HashedPath(auditDirectory, "files", path)), parseOptions, path: path))
            .ToImmutableArray();
        var missing = 0;
        var metadata = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (var path in dump.References)
        {
            var file = HashedPath(auditDirectory, "refs", path);
            if (!references.TryGetValue(file, out var reference))
            {
                if (!File.Exists(file))
                {
                    missing++;
                    continue;
                }

                reference = MetadataReference.CreateFromFile(file);
                references[file] = reference;
            }

            metadata.Add(reference);
        }

        // The contract binder resolves SharpProof's own attributes from the compilation
        // and only trusts the build that is running the analyzer, so the audit must
        // reference that same assembly for the contract API to exist.
        metadata.Add(ContractAttributesReference(references));
        // NoWarn lists numbers (1591) while compiler diagnostics are named (CS1591).
        var suppressed = dump.NoWarn.ToImmutableDictionary(
            code => code.All(char.IsDigit) ? "CS" + code : code,
            static _ => ReportDiagnostic.Suppress,
            StringComparer.Ordinal);
        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            allowUnsafe: dump.AllowUnsafe,
            checkOverflow: dump.CheckOverflow,
            nullableContextOptions: dump.Nullable)
            .WithSpecificDiagnosticOptions(suppressed);
        return (CSharpCompilation.Create(dump.Name, trees, metadata.ToImmutable(), options), missing);
    }

    // The analyzer's own contract attributes, loaded once per repository.
    private static MetadataReference ContractAttributesReference(Dictionary<string, MetadataReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        var file = typeof(global::SharpProof.Attributes.Contract).Assembly.Location;
        if (!references.TryGetValue(file, out var reference))
        {
            reference = MetadataReference.CreateFromFile(file);
            references[file] = reference;
        }

        return reference;
    }

    // The language version is recorded as the MSBuild property value: a number such as
    // "13", or a keyword such as "preview" or "latest". An unrecognized value falls back
    // to the compiler's default.
    private static LanguageVersion ParseLanguageVersion(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Equals("preview", StringComparison.OrdinalIgnoreCase))
        {
            return LanguageVersion.Preview;
        }

        if (value.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            return LanguageVersion.Latest;
        }

        return Enum.TryParse<LanguageVersion>("CSharp" + value, ignoreCase: true, out var parsed) ? parsed : LanguageVersion.Default;
    }

    private static string? NonCallableKind(SyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node switch
        {
            ConstructorDeclarationSyntax => "constructor",
            DestructorDeclarationSyntax => "destructor",
            OperatorDeclarationSyntax => "operator",
            ConversionOperatorDeclarationSyntax => "conversion",
            AccessorDeclarationSyntax => "accessor",
            LocalFunctionStatementSyntax => "local function",
            LambdaExpressionSyntax => "lambda",
            AnonymousMethodExpressionSyntax => "anonymous method",
            _ => null,
        };
    }

    private static bool IsProductProject(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        var name = Path.GetFileNameWithoutExtension(projectPath);
        return !NonProductDirectory.IsMatch(projectPath.Replace('\\', '/')) && !NonProductName.IsMatch(name);
    }

    private static string HashedPath(string auditDirectory, string folder, string path)
    {
        ArgumentNullException.ThrowIfNull(auditDirectory);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(path);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return Path.Combine(auditDirectory, folder, hash);
    }

    // The compiler sees the inputs under the build's root; the report names them
    // relative to the repository's checkout.
    private static string RelativePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        const string prefix = "/work/src/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }

    private static ProjectDump ReadDump(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var dump = new ProjectDump { LanguageVersion = "default" };
        var defines = string.Empty;
        var noWarn = string.Empty;
        var nullable = string.Empty;
        var unsafeText = string.Empty;
        var checkedText = string.Empty;
        var compile = new List<string>();
        var references = new List<string>();
        foreach (var line in File.ReadLines(path))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }

            var value = line[(separator + 1)..];
            switch (line[..separator])
            {
                case "PROJECT":
                    dump.Project = value;
                    break;
                case "LANG":
                    dump.LanguageVersion = value;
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
                case "COMPILE":
                    compile.Add(value);
                    break;
                case "REF":
                    references.Add(value);
                    break;
            }
        }

        dump.Defines = [.. defines.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        dump.NoWarn = [.. noWarn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        dump.AllowUnsafe = string.Equals(unsafeText, "true", StringComparison.OrdinalIgnoreCase);
        dump.CheckOverflow = string.Equals(checkedText, "true", StringComparison.OrdinalIgnoreCase);
        dump.Nullable = nullable.Equals("enable", StringComparison.OrdinalIgnoreCase)
            ? NullableContextOptions.Enable
            : NullableContextOptions.Disable;
        dump.Compile = compile;
        dump.References = references;
        return dump;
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
            FailedBuilds = repositories.Sum(static repository => repository.FailedBuilds),
            Families = families,
            Labels = labels,
            SoleBlockers = Merge(repositories.Select(static repository => repository.SoleBlockers)),
            NonCallable = Merge(repositories.Select(static repository => repository.NonCallable)),
            GeneratedSkipped = repositories.Sum(static repository => repository.GeneratedSkipped),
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

    private static string RenderMarkdown(AuditSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var builder = new StringBuilder();
        _ = builder.AppendLine("# OSS audit summary").AppendLine();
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

        _ = builder.AppendLine().AppendLine("## Declarations the audit does not classify").AppendLine();
        foreach (var (kind, count) in total.NonCallable.OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"- {kind}: {count}");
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

    private sealed class ProjectDump
    {
        public string Project { get; set; } = string.Empty;

        public string Name => Path.GetFileNameWithoutExtension(Project);

        public string LanguageVersion { get; set; } = "default";

        public ImmutableArray<string> Defines { get; set; } = [];

        public bool AllowUnsafe { get; set; }

        public bool CheckOverflow { get; set; }

        public NullableContextOptions Nullable { get; set; } = NullableContextOptions.Disable;

        public IReadOnlyList<string> Compile { get; set; } = [];

        public IReadOnlyList<string> References { get; set; } = [];

        // Diagnostic IDs the project suppresses (NoWarn), as MSBuild lists them.
        public ImmutableArray<string> NoWarn { get; set; } = [];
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
    }

    private sealed class RepositorySummary
    {
        public string Id { get; init; } = string.Empty;

        public int Projects { get; init; }

        public int SkippedNonProduct { get; init; }

        public int FailedBuilds { get; init; }

        public int Methods { get; init; }

        public int Exact { get; init; }

        public int CompileErrors { get; init; }

        public int MissingReferences { get; init; }

        public ImmutableSortedDictionary<string, int> NonCallable { get; init; } = ImmutableSortedDictionary<string, int>.Empty;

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
    }

    private sealed class AggregateSummary
    {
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

        public int GeneratedSkipped { get; init; }

        public ImmutableSortedDictionary<string, int> ErrorCodes { get; init; } = ImmutableSortedDictionary<string, int>.Empty;
    }

    private sealed class AuditSummary
    {
        public IReadOnlyList<RepositorySummary> Repositories { get; init; } = [];

        public AggregateSummary Total { get; init; } = new();
    }

    private sealed class MethodRecord
    {
        public string Repository { get; init; } = string.Empty;

        public string Project { get; init; } = string.Empty;

        public string File { get; init; } = string.Empty;

        public int Line { get; init; }

        public string Method { get; init; } = string.Empty;

        public bool Exact { get; init; }

        public ImmutableArray<string> Labels { get; init; } = [];

        public double Milliseconds { get; init; }

        public string? Detail { get; init; }
    }
}
