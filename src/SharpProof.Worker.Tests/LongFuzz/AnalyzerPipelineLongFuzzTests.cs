using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test.LongFuzz;

// Each seed generates one method with one claim and runs it through the
// shipped analyzer, the final-compilation collector, the worker and the CLR.
// Findings: escaped analyzer exceptions (AD0001/SP0049/SP0025), invalid
// manifests or worker responses, analyzer/worker disagreement, a Proven claim
// that the CLR falsifies, and a Refuted claim that no tested input witnesses.
[TestFixture]
[Explicit("Long-running fuzz campaign; select with TestCategory=LongFuzz.")]
[Category(LongFuzzSession.Category)]
[Order(0)]
public sealed class AnalyzerPipelineLongFuzzTests
{
    private const string Harness = "analyzer-pipeline";
    private static readonly ImmutableArray<int> s_ints = [0, 1, 2, 3, -1, 5, 100, int.MaxValue, int.MinValue];
    private static readonly ImmutableArray<int[]?> s_arrays = [null, [], [3, -1, 0]];
    private static readonly ImmutableArray<string?> s_strings = [null, "", "ab", "abc"];

    // A few missing boundaries extend coverage without multiplying the Cartesian grid.
    private static readonly ImmutableArray<(int X, int Y, int[]? Array, string? Text)> s_boundaryInputs =
    [
        (0, -2, null, null),
        (6, 0, null, null),
        (0, 0, [0], null),
        (0, 0, [0, 0], null),
        (100, 0, null, "abcdefg"),
        (0, 0, new int[256], null),
        (0, 0, null, "abcdef"),
    ];

    [Test]
    public async Task GeneratedClaimsAgreeWithAnalyzerWorkerAndRuntime()
    {
        var session = new LongFuzzSession(Harness, harnessIndex: 1, harnessCount: 6);
        foreach (var seed in session.Seeds())
        {
            var (source, mode, claim) = new ContractClaimProgramGenerator(new Random(seed)).Program();
            session.Count("mode:" + mode);
            CaseResult result;
            try
            {
                result = await RunCase(source, mode, session.Count);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                result = new CaseResult("", "", "", [("HarnessException", LongFuzzHit.Error, exception.ToString())]);
            }
            foreach (var (kind, severity, details) in result.Problems)
            {
                session.RecordHit(
                    new LongFuzzHit(kind, severity, seed, claim, result.Outcome, result.Reason, result.Runtime, details, source)
                );
            }
        }
        var summary = session.Finish();

        Assert.That(session.Cases, Is.Not.Zero, "The campaign must run at least one case: " + summary);
    }

    internal sealed record CaseResult(
        string Outcome,
        string Reason,
        string Runtime,
        ImmutableArray<(string Kind, string Severity, string Details)> Problems
    )
    {
        internal ImmutableArray<(string Kind, string Severity, string Details)> Problems { get; init; } =
            Problems.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(Problems)) : Problems;
        public string Outcome { get; init; } = Outcome ?? throw new System.ArgumentNullException(nameof(Outcome));
        public string Reason { get; init; } = Reason ?? throw new System.ArgumentNullException(nameof(Reason));
        public string Runtime { get; init; } = Runtime ?? throw new System.ArgumentNullException(nameof(Runtime));
    }

    internal static async Task<CaseResult> RunCase(string source, string mode, Action<string> count)
    {
        System.ArgumentNullException.ThrowIfNull(count);
        System.ArgumentNullException.ThrowIfNull(mode);
        System.ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: []),
            "/project/Subject.cs",
            Encoding.UTF8
        );
        var compilation = CSharpCompilation.Create(
            "Fuzz_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        if (compilation.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            count("compile-error");
            return new CaseResult("", "", "", []);
        }
        count("compiled");
        var problems = ImmutableArray.CreateBuilder<(string, string, string)>();
        using var temp = new TempDirectory("sharpproof-longfuzz-");
        var manifestPath = Path.Combine(temp.FullName, "manifest.json");
        var optionBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        optionBuilder["build_property._SharpProofCompilerManifestPath"] = manifestPath;
        optionBuilder["build_property._SharpProofCompilationTargetFramework"] = "net9.0";
        optionBuilder["build_property._SharpProofProjectDirectory"] = "/project";
        optionBuilder["build_property.SharpProofVerifyMaximumExpressionDepth"] = WorkerBudgets.DefaultMaximumExpressionDepth.ToString(
            CultureInfo.InvariantCulture
        );
        optionBuilder["build_property.SharpProofProfile"] = "advisory";
        optionBuilder["build_property.SharpProofFeatures"] = "all";
        optionBuilder["build_property.SharpProofVerifyPolicy"] = "advisory";
        optionBuilder["build_property.SharpProofAssumptionPolicy"] = "allow";
        var options = optionBuilder.ToImmutable();
        var exceptions = ImmutableStack<string>.Empty;
        var withAnalyzers = compilation.WithAnalyzers(
            [new SharpProofAnalyzer(), new FinalCompilationCollectorAnalyzer()],
            new CompilationWithAnalyzersOptions(
                new AnalyzerOptions([], new OptionsProvider(options)),
                (exception, analyzer, _) =>
                {
                    System.ArgumentNullException.ThrowIfNull(exception);
                    System.ArgumentNullException.ThrowIfNull(analyzer);
                    ImmutableInterlocked.Push(ref exceptions, analyzer.GetType().Name + ": " + exception);
                },
                concurrentAnalysis: false,
                logAnalyzerExecutionTime: false
            )
        );
        var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        foreach (var exception in exceptions)
        {
            problems.Add(("AnalyzerException", LongFuzzHit.Error, exception));
        }
        foreach (var diagnostic in diagnostics)
        {
            count("diag:" + diagnostic.Id);
            if (diagnostic.Id is "AD0001" or "SP0049" or "SP0025")
            {
                problems.Add(("AnalyzerDiagnostic-" + diagnostic.Id, LongFuzzHit.Error, diagnostic.ToString()));
            }
        }
        var reportedModel = ImmutableArray<WorkerModelValue>.Empty;
        WorkerClaimOutcome? outcome = null;
        var reason = "";
        string? resourceLockException = null;
        if (File.Exists(manifestPath))
        {
            count("manifest");
            try
            {
                var artifact = CompilerManifestArtifactJson.Deserialize(
                    await File.ReadAllTextAsync(manifestPath),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                );
                using var project = await ShadowTestProject.CreateAsync(artifact);
                artifact = project.Artifact;
                using var worker = SharpProofWorker.Create(project.Request.Budgets);
                var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
                if (response.Errors.Length > 0)
                {
                    problems.Add(
                        (
                            "WorkerErrors",
                            LongFuzzHit.Error,
                            string.Join(" | ", response.Errors.Select(error => error.Code + ":" + error.Message))
                        )
                    );
                }
                if (!WorkerProtocolJson.Validate(response).IsValid)
                {
                    problems.Add(("WorkerResponseInvalid", LongFuzzHit.Error, "The worker response failed protocol validation."));
                }
                var claims = response
                    .ClaimResults.Where(result =>
                        artifact.Manifest.Claims.Any(claim =>
                            claim is null
                                ? throw new System.ArgumentNullException(nameof(claim))
                                : (claim.ClaimId == result.ClaimId && claim.CallableId.Contains("Target", StringComparison.Ordinal))
                        )
                    )
                    .ToImmutableArray();
                if (claims.Length == 1)
                {
                    // The former array copy rejected a default protocol model here,
                    // inside the worker-error capture and before publishing an outcome.
                    if (claims[0].Model.IsDefault)
                    {
                        throw new InvalidDataException("The reported entry model is uninitialized.");
                    }
                    reportedModel = claims[0].Model;
                    outcome = claims[0].Outcome;
                    resourceLockException = ResourceLockException(claims[0].EffectWitness?.Detail);
                    reason = claims[0].Reason.ToString();
                    count("outcome:" + outcome + (outcome == WorkerClaimOutcome.Unknown ? ":" + reason : ""));
                }
                else
                {
                    count("target-claims:" + claims.Length);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                problems.Add(("WorkerException", LongFuzzHit.Error, exception.ToString()));
            }
        }
        else
        {
            count("no-manifest");
        }

        if (outcome == WorkerClaimOutcome.Proven)
        {
            foreach (var diagnostic in diagnostics.Where(diagnostic => diagnostic.Id is "SP0030" or "SP0013"))
            {
                problems.Add(("AnalyzerWorkerDisagree", LongFuzzHit.Error, diagnostic.ToString()));
            }
        }

        var exactReproduced = false;
        if (outcome == WorkerClaimOutcome.Refuted)
        {
            var replay = ExactCounterexampleReplay.Run(source, mode, reportedModel);
            exactReproduced = replay.Status == ExactReplayStatus.Reproduced;
            count("exact-replay:" + replay.Status);
            if (replay.Status is ExactReplayStatus.Mismatch or ExactReplayStatus.InvalidModel or ExactReplayStatus.HarnessError)
            {
                problems.Add(("ExactCounterexample" + replay.Status, LongFuzzHit.Error, replay.Detail));
            }
        }

        var runtime = "";
        if (outcome is WorkerClaimOutcome.Proven or WorkerClaimOutcome.Refuted)
        {
            // Most refutations that the grid misses need a particular value or
            // length, so a refuted claim also gets a large sample of inputs.
            var observation = RuntimeOracle.Observe(
                source,
                mode,
                resourceLockException,
                sampleWidely: outcome == WorkerClaimOutcome.Refuted
            );
            runtime = observation.Error ?? observation.Violation ?? "no violation on " + observation.Inputs + " inputs";
            if (observation.Error != null)
            {
                problems.Add(("RuntimeHarness", LongFuzzHit.Error, observation.Error));
            }
            else if (outcome == WorkerClaimOutcome.Proven && observation.Violation != null)
            {
                problems.Add(("FalseProven", LongFuzzHit.Error, observation.Violation));
            }
            else if (outcome == WorkerClaimOutcome.Refuted && observation.Violation == null && !exactReproduced)
            {
                count("refuted-not-observed");
                problems.Add(
                    (
                        "RefutedNotObserved",
                        LongFuzzHit.Warning,
                        "No tested input violates the claim the worker refuted (" + observation.Inputs + " inputs)."
                    )
                );
            }
        }
        return new CaseResult(outcome?.ToString() ?? "None", reason, runtime, problems.ToImmutable());
    }

    // Constructing a framework exception with its default message reads a
    // resource string under a lock, which the worker reports as an
    // EnforcePure violation. The oracle cannot see the lock, so it watches for
    // the exception itself, including one the method catches.
    private static string? ResourceLockException(string? witness)
    {
        if (witness?.StartsWith(IrOpaqueCallSite.ExceptionResourceLockPrefix, StringComparison.Ordinal) != true)
        {
            return null;
        }
        var kind = witness[IrOpaqueCallSite.ExceptionResourceLockPrefix.Length..];
        return kind.EndsWith("Exception", StringComparison.Ordinal) ? kind : kind + "Exception";
    }

    internal sealed record Observation(string? Violation, string? Error, int Inputs);

    // Executes the Release-compiled method on a fixed input grid. EnforcePure
    // tracks direct State writes through a property and supported ref-alias
    // assignments after their stores, so net-zero writes remain observable.
    internal static class RuntimeOracle
    {
        private const string TrackedState =
            "private static int s_state; public static int StateWrites; "
            + "public static int State { get { return s_state; } set { s_state = value; StateWrites++; } }";

        private const string TargetDeclaration = "public static int Target(";

        internal static Observation Run(string source, string mode)
        {
            return Observe(source, mode, null, false);
        }

        internal static Observation Observe(string source, string mode, string? resourceLockException, bool sampleWidely)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(mode);
            return RunCore(source, mode, null, resourceLockException, sampleWidely);
        }

        internal static Observation RunExact(string source, string mode, ExactReplayInput exactInput)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(mode);
            ArgumentNullException.ThrowIfNull(exactInput);
            return RunCore(source, mode, exactInput, null, false);
        }

        private static Observation RunCore(
            string source,
            string mode,
            ExactReplayInput? exactInput,
            string? resourceLockException,
            bool sampleWidely
        )
        {
            System.ArgumentNullException.ThrowIfNull(mode);
            System.ArgumentNullException.ThrowIfNull(source);
            var trackWrites = mode == ContractClaimProgramGenerator.EnforcePure;
            var runtimeSource = source;
            if (trackWrites)
            {
                var instrumented = InstrumentPureStateWrites(source);
                if (instrumented.Error != null)
                {
                    return new(null, instrumented.Error, 0);
                }
                runtimeSource = instrumented.Source!;
            }
            if (mode == ContractClaimProgramGenerator.ZeroAllocations)
            {
                // The optimizing JIT removes allocations whose object never
                // escapes, such as new int[n].Length. The claim is about the
                // compiled program, so measure the method unoptimized.
                runtimeSource = runtimeSource.Replace(
                    TargetDeclaration,
                    "[System.Runtime.CompilerServices.MethodImpl("
                        + "System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] "
                        + TargetDeclaration,
                    StringComparison.Ordinal
                );
            }
            var tree = CSharpSyntaxTree.ParseText(runtimeSource, new CSharpParseOptions(LanguageVersion.CSharp12));
            var compilation = CSharpCompilation.Create(
                "FuzzRt_" + Guid.NewGuid().ToString("N"),
                [tree],
                TestMetadataReferences.WithSharpProof,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release,
                    nullableContextOptions: NullableContextOptions.Enable
                )
            );
            using var image = new MemoryStream();
            var emit = compilation.Emit(image);
            if (!emit.Success)
            {
                return new(null, "emit failed " + string.Join(";", emit.Diagnostics), 0);
            }
            var context = new AssemblyLoadContext("longfuzz", isCollectible: true);
            try
            {
                image.Position = 0;
                var type = context.LoadFromStream(image).GetType("C")!;
                var model = compilation.GetSemanticModel(tree);
                var sourceIntegers = tree.GetRoot()
                    .DescendantNodes()
                    .OfType<LiteralExpressionSyntax>()
                    .Select(literal => model.GetConstantValue(literal.Parent is PrefixUnaryExpressionSyntax unary ? unary : literal))
                    .Where(static constant => constant is { HasValue: true, Value: int })
                    .Select(static constant =>
                        (
                            (!constant.HasValue)
                                ? throw new System.ArgumentException("Value must be initialized.", nameof(constant))
                                : ((int)constant.Value!)
                        )
                    )
                    .Distinct()
                    .Order()
                    .ToImmutableArray();
                var stringLengths = SourceStringLengths(tree, model).Distinct().Order().ToImmutableArray();
                var arrayLengths = SourceArrayLengths(tree, model).Distinct().Order().ToImmutableArray();
                return Execute(
                    type,
                    mode,
                    trackWrites,
                    sourceIntegers,
                    stringLengths,
                    arrayLengths,
                    exactInput,
                    resourceLockException,
                    sampleWidely
                );
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new(null, exception.ToString(), 0);
            }
            finally
            {
                context.Unload();
            }
        }

        private static (string? Source, string? Error) InstrumentPureStateWrites(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
            var root = tree.GetRoot();
            var compilation = CSharpCompilation.Create(
                "FuzzInstrument_" + Guid.NewGuid().ToString("N"),
                [tree],
                TestMetadataReferences.WithSharpProof,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
            );
            var model = compilation.GetSemanticModel(tree);
            var stateFields = root.DescendantNodes()
                .OfType<FieldDeclarationSyntax>()
                .SelectMany(field =>
                    field.Declaration.Variables.Select(variable =>
                        (Field: field, Variable: variable, Symbol: model.GetDeclaredSymbol(variable) as IFieldSymbol)
                    )
                )
                .Where(static candidate =>
                    candidate.Symbol
                        is {
                            Name: "State",
                            IsStatic: true,
                            DeclaredAccessibility: Accessibility.Public,
                            Type.SpecialType: SpecialType.System_Int32
                        }
                )
                .ToImmutableArray();
            if (stateFields.Length != 1)
            {
                return (null, Unsupported("could not uniquely identify the public static int State field"));
            }

            var stateField = stateFields[0];
            if (
                stateField.Field.Declaration.Variables.Count != 1
                || stateField.Variable.Initializer != null
                || stateField.Field.AttributeLists.Count != 0
            )
            {
                return (null, Unsupported("State field declaration is outside the supported generator shape"));
            }

            bool RefersToState(ExpressionSyntax expression)
            {
                ArgumentNullException.ThrowIfNull(expression);
                return SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(expression).Symbol, stateField.Symbol);
            }

            var changes = ImmutableArray.CreateBuilder<TextChange>();
            changes.Add(new(stateField.Field.Span, TrackedState));
            var stateRefExpressions = root.DescendantNodes()
                .OfType<RefExpressionSyntax>()
                .Where(reference => RefersToState(reference.Expression))
                .ToImmutableArray();
            var aliases = ImmutableArray.CreateBuilder<(
                RefExpressionSyntax Reference,
                LocalDeclarationStatementSyntax Statement,
                ExpressionStatementSyntax? Write
            )>();
            foreach (var reference in stateRefExpressions)
            {
                if (
                    reference.Expression is not IdentifierNameSyntax { Identifier.ValueText: "State" }
                    || reference.Parent is not EqualsValueClauseSyntax initializer
                    || initializer.Parent is not VariableDeclaratorSyntax variable
                    || variable.Initializer != initializer
                    || model.GetDeclaredSymbol(variable) is not ILocalSymbol local
                    || variable.Parent is not VariableDeclarationSyntax declaration
                    || declaration.Variables.Count != 1
                    || declaration.Type is not RefTypeSyntax refType
                    || local.Type.SpecialType != SpecialType.System_Int32
                    || declaration.Parent is not LocalDeclarationStatementSyntax localStatement
                    || localStatement.Parent is not (BlockSyntax or SwitchSectionSyntax)
                )
                {
                    return (null, Unsupported("ref State is not a local int alias in a block or switch section"));
                }

                var aliasReferences = root.DescendantNodes()
                    .OfType<IdentifierNameSyntax>()
                    .Where(identifier => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, local))
                    .ToImmutableArray();
                if (local.RefKind == RefKind.Ref && refType.ReadOnlyKeyword.IsKind(SyntaxKind.None))
                {
                    // Switch labels own a statement list without an intervening block.
                    // Require the store in that same list, never across case sections.
                    var statements = localStatement.Parent is BlockSyntax block
                        ? block.Statements
                        : ((SwitchSectionSyntax)localStatement.Parent).Statements;
                    var index = statements.IndexOf(localStatement);
                    if (
                        index < 0
                        || index + 1 >= statements.Count
                        || statements[index + 1] is not ExpressionStatementSyntax writeStatement
                        || writeStatement.Expression is not AssignmentExpressionSyntax assignment
                        || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        || assignment.Right is RefExpressionSyntax
                        || assignment.Left is not IdentifierNameSyntax left
                        || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(left).Symbol, local)
                        || aliasReferences.Length != 1
                        || !ReferenceEquals(aliasReferences[0], left)
                    )
                    {
                        return (null, Unsupported("mutable ref State alias does not match the generated adjacent simple assignment shape"));
                    }
                    aliases.Add((reference, localStatement, writeStatement));
                }
                else if (!refType.ReadOnlyKeyword.IsKind(SyntaxKind.None) && local.RefKind != RefKind.None)
                {
                    if (aliasReferences.Any(IsByRefUse))
                    {
                        return (null, Unsupported("read-only ref State alias escapes through a by-reference use"));
                    }
                    aliases.Add((reference, localStatement, null));
                }
                else
                {
                    return (null, Unsupported("ref State alias kind is unsupported"));
                }
            }

            if (
                root.DescendantNodes()
                    .OfType<ArgumentSyntax>()
                    .Any(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None) && RefersToState(argument.Expression))
                || root.DescendantNodes()
                    .OfType<PrefixUnaryExpressionSyntax>()
                    .Any(unary => unary.IsKind(SyntaxKind.AddressOfExpression) && RefersToState(unary.Operand))
            )
            {
                return (null, Unsupported("State is passed or exposed by reference outside a supported local alias"));
            }

            foreach (var alias in aliases.ToImmutable())
            {
                changes.Add(new TextChange(alias.Reference.Expression.Span, "s_state"));
                if (alias.Write != null)
                {
                    // Increment only after the assignment completed. If evaluating
                    // its RHS throws, execution never reaches this inserted count.
                    changes.Add(new TextChange(new TextSpan(alias.Write.Span.End, 0), " StateWrites++;"));
                }
            }

            return (tree.GetText().WithChanges(changes.ToImmutable()).ToString(), null);

            bool IsByRefUse(IdentifierNameSyntax identifier)
            {
                ArgumentNullException.ThrowIfNull(identifier);
                SyntaxNode use = identifier;
                while (use.Parent is ParenthesizedExpressionSyntax parenthesized && ReferenceEquals(parenthesized.Expression, use))
                {
                    use = parenthesized;
                }
                if (
                    use.Parent is RefExpressionSyntax
                    || use.Parent is PrefixUnaryExpressionSyntax addressOf && addressOf.IsKind(SyntaxKind.AddressOfExpression)
                    || use.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, use)
                    || use.Parent is PostfixUnaryExpressionSyntax postfix
                        && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                    || use.Parent is PrefixUnaryExpressionSyntax prefix
                        && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                )
                {
                    return true;
                }
                return use.Parent is ArgumentSyntax argument
                    && model.GetOperation(argument) is IArgumentOperation { Parameter.RefKind: not RefKind.None };
            }

            static string Unsupported(string reason)
            {
                ArgumentNullException.ThrowIfNull(reason);
                return "unsupported EnforcePure runtime oracle: " + reason;
            }
        }

        private static IEnumerable<int> SourceStringLengths(SyntaxTree tree, SemanticModel model)
        {
            System.ArgumentNullException.ThrowIfNull(model);
            System.ArgumentNullException.ThrowIfNull(tree);
            var maximumLength = s_strings
                .Concat(s_boundaryInputs.Select(static input => input.Text))
                .OfType<string>()
                .Max(static text => text.Length);
            foreach (var comparison in tree.GetRoot().DescendantNodes().OfType<BinaryExpressionSyntax>())
            {
                if (
                    comparison.Kind()
                    is not (
                        SyntaxKind.EqualsExpression
                        or SyntaxKind.NotEqualsExpression
                        or SyntaxKind.LessThanExpression
                        or SyntaxKind.LessThanOrEqualExpression
                        or SyntaxKind.GreaterThanExpression
                        or SyntaxKind.GreaterThanOrEqualExpression
                    )
                )
                {
                    continue;
                }
                var constant =
                    model.GetSymbolInfo(comparison.Left).Symbol
                        is IPropertySymbol { Name: "Length", ContainingType.SpecialType: SpecialType.System_String }
                        ? comparison.Right
                    : model.GetSymbolInfo(comparison.Right).Symbol
                        is IPropertySymbol { Name: "Length", ContainingType.SpecialType: SpecialType.System_String }
                        ? comparison.Left
                    : null;
                if (constant == null || model.GetConstantValue(constant) is not { HasValue: true, Value: int value })
                {
                    continue;
                }
                // Keep allocations within the existing text sample size. Adjacent
                // lengths exercise both sides of ordinary relational boundaries.
                for (var length = (long)value - 1; length <= (long)value + 1; length++)
                {
                    if (length >= 0 && length <= maximumLength)
                    {
                        yield return (int)length;
                    }
                }
            }
        }

        private static IEnumerable<int> SourceArrayLengths(SyntaxTree tree, SemanticModel model)
        {
            System.ArgumentNullException.ThrowIfNull(model);
            System.ArgumentNullException.ThrowIfNull(tree);
            var maximumLength = s_arrays
                .Concat(s_boundaryInputs.Select(static input => input.Array))
                .OfType<int[]>()
                .Max(static array => array.Length);
            foreach (var comparison in tree.GetRoot().DescendantNodes().OfType<BinaryExpressionSyntax>())
            {
                if (
                    comparison.Kind()
                    is not (
                        SyntaxKind.EqualsExpression
                        or SyntaxKind.NotEqualsExpression
                        or SyntaxKind.LessThanExpression
                        or SyntaxKind.LessThanOrEqualExpression
                        or SyntaxKind.GreaterThanExpression
                        or SyntaxKind.GreaterThanOrEqualExpression
                    )
                )
                {
                    continue;
                }
                var constant =
                    IsArrayLength(comparison.Left, model) ? comparison.Right
                    : IsArrayLength(comparison.Right, model) ? comparison.Left
                    : null;
                if (constant == null || model.GetConstantValue(constant) is not { HasValue: true, Value: int value })
                {
                    continue;
                }
                for (var length = (long)value - 1; length <= (long)value + 1; length++)
                {
                    if (length >= 0 && length <= maximumLength)
                    {
                        yield return (int)length;
                    }
                }
            }
        }

        private static bool IsArrayLength(ExpressionSyntax expression, SemanticModel model)
        {
            System.ArgumentNullException.ThrowIfNull(model);
            while (true)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        break;
                    case ConditionalExpressionSyntax zeroTrue when IsZero(zeroTrue.WhenTrue, model):
                        expression = zeroTrue.WhenFalse;
                        break;
                    case ConditionalExpressionSyntax zeroFalse when IsZero(zeroFalse.WhenFalse, model):
                        expression = zeroFalse.WhenTrue;
                        break;
                    case BinaryExpressionSyntax coalesce
                        when coalesce.IsKind(SyntaxKind.CoalesceExpression) && IsZero(coalesce.Right, model):
                        expression = coalesce.Left;
                        break;
                    case MemberAccessExpressionSyntax member:
                        return IsIntArrayLength(member.Expression, member, model);
                    case ConditionalAccessExpressionSyntax conditionalAccess:
                        return conditionalAccess.WhenNotNull is MemberBindingExpressionSyntax binding
                            && IsIntArrayLength(conditionalAccess.Expression, binding, model);
                    default:
                        return false;
                }
            }
        }

        private static bool IsIntArrayLength(ExpressionSyntax receiver, ExpressionSyntax member, SemanticModel model)
        {
            System.ArgumentNullException.ThrowIfNull(member);
            System.ArgumentNullException.ThrowIfNull(model);
            System.ArgumentNullException.ThrowIfNull(receiver);
            return model.GetTypeInfo(receiver).Type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Int32 }
                && model.GetSymbolInfo(member).Symbol
                    is IPropertySymbol { Name: "Length", ContainingType.SpecialType: SpecialType.System_Array };
        }

        private static bool IsZero(ExpressionSyntax expression, SemanticModel model)
        {
            System.ArgumentNullException.ThrowIfNull(expression);
            System.ArgumentNullException.ThrowIfNull(model);
            return model.GetConstantValue(expression) is { HasValue: true, Value: int value } && value == 0;
        }

        private static Observation Execute(
            Type type,
            string mode,
            bool trackWrites,
            ImmutableArray<int> sourceIntegers,
            ImmutableArray<int> stringLengths,
            ImmutableArray<int> arrayLengths,
            ExactReplayInput? exactInput,
            string? resourceLockException,
            bool sampleWidely
        )
        {
            if (arrayLengths.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(arrayLengths));
            }
            if (sourceIntegers.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(sourceIntegers));
            }
            if (stringLengths.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(stringLengths));
            }
            System.ArgumentNullException.ThrowIfNull(type);
            var target = type.GetMethod("Target", BindingFlags.Public | BindingFlags.Static)!;
            var pre = type.GetMethod("Pre", BindingFlags.Public | BindingFlags.Static)!;
            var post = type.GetMethod("Post", BindingFlags.Public | BindingFlags.Static)!;
            var other = type.GetField("Other")!;
            var writes = type.GetField("StateWrites");
            var stateField = type.GetField("State");
            var stateProperty = type.GetProperty("State");
            int GetState()
            {
                return (int)(stateField?.GetValue(null) ?? stateProperty!.GetValue(null))!;
            }
            void Reset()
            {
                if (stateField != null)
                {
                    stateField.SetValue(null, 0);
                }
                else
                {
                    stateProperty!.SetValue(null, 0);
                }
                writes?.SetValue(null, 0);
                other.SetValue(null, 0);
            }
            var inputs = 0;
            IEnumerable<(int X, int Y, int[]? Array, string? Text)> candidates = exactInput is { } exact
                ? [(exact.X, exact.Y, null, exact.Text)]
                : Inputs(sourceIntegers, stringLengths, arrayLengths).Concat(sampleWidely ? SampledInputs() : []);
            foreach (var (x, y, a, s) in candidates)
            {
                Reset();
                if (!(bool)pre.Invoke(null, [x, y, a?.ToArray(), s])!)
                {
                    continue;
                }
                inputs++;
                ImmutableArray<object?> args = [x, y, a?.ToArray(), s];
                object? result = null;
                Exception? thrown = null;
                Reset();
                var locked = false;
                var thread = Environment.CurrentManagedThreadId;
                void Watch(object? sender, FirstChanceExceptionEventArgs raised)
                {
                    locked |= Environment.CurrentManagedThreadId == thread && raised.Exception.GetType().Name == resourceLockException;
                }
                if (resourceLockException != null)
                {
                    AppDomain.CurrentDomain.FirstChanceException += Watch;
                }
                try
                {
                    result = target.Invoke(null, args.ToArray());
                }
                catch (TargetInvocationException exception)
                {
                    thrown = exception.InnerException;
                }
                finally
                {
                    AppDomain.CurrentDomain.FirstChanceException -= Watch;
                }
                var input =
                    "x="
                    + x
                    + " y="
                    + y
                    + " a="
                    + (a == null ? "null" : "[" + string.Join(",", a) + "]")
                    + " s="
                    + (s == null ? "null" : "\"" + s + "\"");
                var violation = Check(
                    mode,
                    thrown,
                    result,
                    args,
                    a,
                    input,
                    GetState(),
                    (int)other.GetValue(null)!,
                    trackWrites ? (int)writes!.GetValue(null)! : 0,
                    () => Measure(target, x, y, a, s, Reset),
                    post,
                    x,
                    y
                );
                violation ??= locked ? "raised " + resourceLockException + " (resource lock) on " + input : null;
                if (violation != null)
                {
                    return new(violation, null, inputs);
                }
            }
            return new(null, null, inputs);
        }

        // A fixed-seed sample that stops at the first violation: small values,
        // values near the overflow boundaries, and arrays and strings long
        // enough for the generator's length conditions, often as long as x or y.
        private static IEnumerable<(int X, int Y, int[]? Array, string? Text)> SampledInputs()
        {
            const int Samples = 100_000;
            const int Lengths = 40;
            ImmutableArray<int> boundaries = [int.MinValue, int.MinValue / 2, -65536, -256, 256, 65536, int.MaxValue / 2, int.MaxValue];
            var random = new Random(1);
            int Integer()
            {
                return random.Next(10) switch
                {
                    0 => random.Next(int.MinValue, int.MaxValue),
                    1 => 1 << random.Next(32),
                    < 5 => unchecked(boundaries[random.Next(boundaries.Length)] + random.Next(-10, 11)),
                    _ => random.Next(-16, Lengths),
                };
            }
            int Length(int x, int y)
            {
                var candidate = random.Next(4) switch
                {
                    0 => x,
                    1 => y,
                    _ => random.Next(Lengths),
                };
                return candidate is >= 0 and < Lengths ? candidate : random.Next(Lengths);
            }
            for (var i = 0; i < Samples; i++)
            {
                var x = Integer();
                var y = random.Next(4) == 0 ? x : Integer();
                int[]? array = null;
                if (random.Next(6) != 0)
                {
                    array = new int[Length(x, y)];
                    for (var j = 0; j < array.Length; j++)
                    {
                        array[j] = random.Next(2) == 0 ? 0 : Integer();
                    }
                }
                var text = random.Next(6) == 0 ? null : new string("a\0\uffff"[random.Next(3)], Length(x, y));
                yield return (x, y, array, text);
            }
        }

        private static IEnumerable<(int X, int Y, int[]? Array, string? Text)> Inputs(
            ImmutableArray<int> sourceIntegers,
            ImmutableArray<int> stringLengths,
            ImmutableArray<int> arrayLengths
        )
        {
            if (arrayLengths.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(arrayLengths));
            }
            if (sourceIntegers.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(sourceIntegers));
            }
            if (stringLengths.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(stringLengths));
            }
            foreach (var x in s_ints)
            {
                foreach (var y in s_ints)
                {
                    foreach (var array in s_arrays)
                    {
                        foreach (var text in s_strings)
                        {
                            yield return (x, y, array, text);
                        }
                    }
                }
            }
            foreach (var boundary in s_boundaryInputs)
            {
                yield return boundary;
            }
            // Match actual source constants without expanding the Cartesian grid.
            // Each additional integer is exercised independently in both parameters.
            foreach (var value in sourceIntegers.Where(static value => !s_ints.Contains(value)))
            {
                if (!s_boundaryInputs.Contains((value, 0, null, null)))
                {
                    yield return (value, 0, null, null);
                }
                if (!s_boundaryInputs.Contains((0, value, null, null)))
                {
                    yield return (0, value, null, null);
                }
            }
            foreach (var length in stringLengths)
            {
                var text = s_strings
                    .Concat(s_boundaryInputs.Select(static input => input.Text))
                    .OfType<string>()
                    .FirstOrDefault(text => text.Length == length)
                    ?? new string('x', length);
                if (!s_strings.Contains(text) && !s_boundaryInputs.Contains((0, 0, null, text)))
                {
                    yield return (0, 0, null, text);
                }
            }
            var existingLengths = s_arrays
                .Concat(s_boundaryInputs.Select(static input => input.Array))
                .OfType<int[]>()
                .Where(static array => array.All(static value => value == 0))
                .Select(static array => array.Length)
                .ToImmutableHashSet();
            foreach (var length in arrayLengths.Where(length => !existingLengths.Contains(length)))
            {
                yield return (0, 0, new int[length], null);
            }
        }

        private static string? Check(
            string mode,
            Exception? thrown,
            object? result,
            ImmutableArray<object?> args,
            int[]? original,
            string input,
            int state,
            int other,
            int stateWrites,
            Func<long> measure,
            MethodInfo post,
            int x,
            int y
        )
        {
            System.ArgumentNullException.ThrowIfNull(input);
            System.ArgumentNullException.ThrowIfNull(measure);
            if (args.IsDefault)
            {
                throw new ArgumentNullException(nameof(args));
            }
            switch (mode)
            {
                case ContractClaimProgramGenerator.DoesNotThrow:
                    return thrown == null ? null : "threw " + thrown.GetType().Name + " on " + input;
                case ContractClaimProgramGenerator.EnforcePure:
                    if (stateWrites != 0 || state != 0 || other != 0 || (original != null && !((int[])args[2]!).SequenceEqual(original)))
                    {
                        return "mutated state (State=" + state + ", State writes=" + stateWrites + ", Other=" + other + ") on " + input;
                    }
                    return null;
                case ContractClaimProgramGenerator.ZeroAllocations:
                    // Throwing allocates the exception object, so an escaping
                    // exception is an allocation witness on its own.
                    if (thrown != null)
                    {
                        return "threw " + thrown.GetType().Name + " (exception object allocated) on " + input;
                    }
                    var allocated = measure();
                    return allocated > 0 ? "allocated " + allocated + " bytes on " + input : null;
                default:
                    if (thrown == null && !(bool)post.Invoke(null, [(int)result!, x, y, 0, state])!)
                    {
                        return "postcondition false with result " + result + " on " + input;
                    }
                    return null;
            }
        }

        private static long Measure(MethodInfo target, int x, int y, int[]? a, string? s, Action reset)
        {
            System.ArgumentNullException.ThrowIfNull(reset);
            System.ArgumentNullException.ThrowIfNull(target);
            var call = target.CreateDelegate<Func<int, int, int[]?, string?, int>>();
            reset();
            _ = call(x, y, a?.ToArray(), s);
            var minimum = long.MaxValue;
            for (var i = 0; i < 3; i++)
            {
                var copy = a?.ToArray();
                reset();
                var before = GC.GetAllocatedBytesForCurrentThread();
                _ = call(x, y, copy, s);
                minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            return minimum;
        }
    }

    private sealed class OptionsProvider(ImmutableDictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _options = new DictionaryOptions(
            (values ?? throw new System.ArgumentNullException(nameof(values)))
        );

        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            System.ArgumentNullException.ThrowIfNull(tree);
            return _options;
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            System.ArgumentNullException.ThrowIfNull(textFile);
            return _options;
        }
    }

    private sealed class DictionaryOptions(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        private readonly ImmutableDictionary<string, string> _guarded_values = values
            ?? throw new System.ArgumentNullException(nameof(values));

        public override bool TryGetValue(string key, out string value)
        {
            if (_guarded_values.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }
            value = string.Empty;
            return false;
        }
    }
}
