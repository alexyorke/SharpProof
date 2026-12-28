using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using SharpProof.Frontend;
using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker;

namespace SharpProof.Fuzz;

internal sealed record TotalProgramSourceCase(string Member, ImmutableArray<object?> Arguments, bool IsLoop)
{
    internal bool AbstractStringContents { get; init; }
    public string Member { get; init; } = Member ?? throw new System.ArgumentNullException(nameof(Member));
    public ImmutableArray<object?> Arguments { get; init; } = Arguments.IsDefault ? throw new System.ArgumentNullException(nameof(Arguments)) : Arguments;
}

internal sealed record TotalProgramSourceResult(int Cases, int Agreements, int NativeProofs,
    int NativeRefutations, int ExceptionalExits, ImmutableArray<FuzzFailure> Failures)
{
    public ImmutableArray<FuzzFailure> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;
}

internal sealed class TotalProgramSourceReplay
{
    private readonly int seed;
    private readonly int maximumParallelism;
    private readonly ImmutableArray<FuzzFailure>.Builder failures = ImmutableArray.CreateBuilder<FuzzFailure>();
    private int totalCases;
    private int agreements;
    private int nativeProofs;
    private int nativeRefutations;
    private int exceptionalExits;

    internal TotalProgramSourceReplay(int seed, int maximumParallelism = FuzzOptions.DefaultMaximumParallelism)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumParallelism, 1);
        ContainerNativeLibrary.InstallZ3ResolverRequired(typeof(Microsoft.Z3.Context).Assembly);
        this.seed = seed;
        this.maximumParallelism = maximumParallelism;
    }

    private sealed record PreparedCase(
        string MethodName,
        object?[] NativeArguments,
        Exception? ExpectedException,
        ImmutableArray<PassiveParameterBinding> Parameters,
        PassiveCallableCandidate? Candidate,
        string? EarlyFailure)
    {
        public string MethodName { get; init; } = MethodName ?? throw new ArgumentNullException(nameof(MethodName));
        public object?[] NativeArguments { get; init; } = NativeArguments ?? throw new ArgumentNullException(nameof(NativeArguments));
        public ImmutableArray<PassiveParameterBinding> Parameters { get; init; } = Parameters.IsDefault
            ? throw new ArgumentException("Array must be initialized.", nameof(Parameters))
            : Parameters;
    }

    private readonly record struct VerifiedCase(
        bool Proven,
        bool Refuted,
        bool Agreed,
        bool ExceptionalExit,
        string? FailureDetail);

    internal TotalProgramSourceResult Result => new(totalCases, agreements, nativeProofs,
        nativeRefutations, exceptionalExits, failures.ToImmutable());

    internal async Task CompareBatchAsync(ImmutableArray<TotalProgramSourceCase> cases,
        int offset, CancellationToken cancellationToken)
    {
        if (cases.IsDefault)
        { throw new ArgumentNullException(nameof(cases)); }
        var count = cases.Length;
        var members = cases.Select(item => item.Member).ToImmutableArray();
        var inputs = cases.Select(item => item.Arguments).ToImmutableArray();
        var loops = cases.Select(item => item.IsLoop).ToImmutableArray();
        totalCases += count;
        var tree = CSharpSyntaxTree.ParseText("public static class TotalGenerated { " + string.Join("\n", members) + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12), "total-fuzz.cs", cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create("TotalProgramFuzz", [tree], TestMetadataReferences.SortedDistinctPlatform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        var (image, emit) = GeneratedCompilationEmitter.Emit(compilation, cancellationToken);
        using var imageScope = image;
        if (!emit.Success)
        { throw new InvalidOperationException(string.Join("\n", emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))); }
        var assemblyContext = new AssemblyLoadContext("TotalProgramFuzz", isCollectible: true);
        try
        {
            image.Position = 0;
            var runtime = assemblyContext.LoadFromStream(image).GetType("TotalGenerated")
                ?? throw new InvalidOperationException("Generated Total type is missing from the emitted assembly.");
            var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, tree);
            var methods = tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(method => method.Identifier.ValueText.StartsWith("Target", StringComparison.Ordinal)).ToImmutableArray();
            if (methods.Length != count)
            { throw new InvalidOperationException("Generated Total method count does not match its case universe."); }

            var preparedBuilder = ImmutableArray.CreateBuilder<PreparedCase>(methods.Length);
            for (var index = 0; index < methods.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var method = methods[index];
                var methodName = method.Identifier.ValueText;
                var nativeArguments = inputs[index].ToArray();
                object? expected = null;
                Exception? expectedException = null;
                try
                {
                    var compiled = runtime.GetMethod(methodName)
                        ?? throw new InvalidOperationException("Generated Total method is missing from the emitted assembly.");
                    expected = compiled.Invoke(null, nativeArguments);
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                { expectedException = exception.InnerException; }
                var factory = new IrFactory();
                var declared = model.GetDeclaredSymbol(method, cancellationToken) as IMethodSymbol
                    ?? throw new InvalidOperationException("Generated Total method has no declared method symbol.");
                var context = new TotalLoweringContext(factory, declared);
                var lower = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model, cancellationToken)!, context, static _ => true, cancellationToken);
                if (!lower.IsExact)
                {
                    preparedBuilder.Add(new(methodName, nativeArguments, expectedException, [], null, methodName + ": incomplete " + lower.Classification.Abstention));
                    continue;
                }
                var aliases = TotalProgramDifferentialOracle.CreateAliases();
                var entries = ImmutableDictionaryCapture.Create(context.Parameters, parameter => parameter.Entry,
                    parameter => TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(parameter.Entry).Type, nativeArguments[parameter.Parameter.Ordinal], aliases, cases[index].AbstractStringContents));
                var observed = expectedException == null ? TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(context.Result!.Value).Type, expected, aliases, cases[index].AbstractStringContents) : null;
                var original = new IrProgramInterpreter(factory).Execute(lower.Program,
                    entries, maximumSteps: FuzzExecutionDefaults.MaximumReplaySteps, cancellationToken: cancellationToken);
                var matches = expectedException == null
                    ? original.Status == IrProgramExecutionStatus.Returned && TotalProgramDifferentialOracle.Equal(original.ReturnValue!, observed!)
                    : expectedException is NullReferenceException && original.Status == IrProgramExecutionStatus.Exception && original.Exception!.Kind == IrExceptionKind.NullReference;
                if (!matches || original.ConsumedApproximation)
                {
                    preparedBuilder.Add(new(methodName, nativeArguments, expectedException, [], null, methodName + ": compiled/original disagreement"));
                    continue;
                }
                var site = factory.CreateOperation("total-fuzz-postcondition");
                IrTerm trueGoal = observed == null ? factory.Boolean(false) : factory.Binary(IrBinaryOperator.Equal,
                    factory.Variable(context.Result!.Value), loops[index] ? factory.Variable(context.Parameters[0].Current) : TotalProgramDifferentialOracle.Term(factory, observed));
                var requirements = ImmutableArray.CreateBuilder<PassiveContractClause>(context.Parameters.Length);
                foreach (var parameter in context.Parameters)
                {
                    requirements.Add(new PassiveContractClause(TotalProgramDifferentialOracle.Observation(factory, parameter.Entry, entries[parameter.Entry], cases[index].AbstractStringContents), factory.Boolean(true), site));
                }
                var referenceParameters = context.Parameters.Where(parameter =>
                    factory.GetVariableInfo(parameter.Entry).Type == factory.ObjectType).ToImmutableArray();
                for (var left = 0; left < referenceParameters.Length; left++)
                {
                    for (var right = left + 1; right < referenceParameters.Length; right++)
                    {
                        var leftParameter = referenceParameters[left];
                        var rightParameter = referenceParameters[right];
                        requirements.Add(new(factory.Binary(ReferenceEquals(
                            nativeArguments[leftParameter.Parameter.Ordinal], nativeArguments[rightParameter.Parameter.Ordinal])
                                ? IrBinaryOperator.Equal : IrBinaryOperator.NotEqual,
                            factory.Variable(leftParameter.Entry), factory.Variable(rightParameter.Entry)), factory.Boolean(true), site));
                    }
                }
                var bindings = context.Parameters.Select(parameter => new PassiveParameterBinding(parameter.Entry, parameter.Current, parameter.PreState)).ToImmutableArray();
                var candidate = new PassiveCallableCandidate(methodName, lower.Program,
                    bindings, context.Result,
                    requirements.ToImmutable(),
                    [new(trueGoal, factory.Boolean(true), site), new(factory.Unary(IrUnaryOperator.Not, trueGoal), factory.Boolean(true), site)]);
                preparedBuilder.Add(new(methodName, nativeArguments, expectedException, bindings, candidate, null));
            }

            var prepared = preparedBuilder.MoveToImmutable();
            var verified = await FuzzRunner.RunIndexedAsync(prepared.Length, maximumParallelism, async (index, token) =>
            {
                var item = prepared[index];
                if (item.EarlyFailure != null)
                {
                    return new VerifiedCase(false, false, false, false, item.EarlyFailure);
                }
                if (!PassiveCallableVcBuilder.TryBuild(item.Candidate!, out var plan, out var reason, token))
                {
                    return new VerifiedCase(false, false, false, false, item.MethodName + ": native admission " + reason);
                }
                using var solver = new PassiveCallableSolver(plan!);
                var proven = await solver.VerifyEnsuresAsync(0, token).ConfigureAwait(false);
                var refuted = await solver.VerifyEnsuresAsync(1, token).ConfigureAwait(false);
                var isProven = proven.Outcome is ProvenOutcome;
                var isRefuted = refuted.Outcome is RefutedOutcome;
                var nativeMatches = item.ExpectedException == null
                    ? isRefuted && refuted.EntryModel.Count == item.Parameters.Length && item.Parameters.All(parameter => refuted.EntryModel.ContainsKey(parameter.Entry))
                    : refuted.Outcome is ProvenOutcome && (await solver.VerifyFeasibilityAsync(token).ConfigureAwait(false)).Kind == PassiveCallableFeasibilityKind.NoModeledNormalReturn;
                if (!isProven || !nativeMatches)
                {
                    return new VerifiedCase(isProven, isRefuted, false, false, item.MethodName + ": native agreement " + proven.Reason + "/" + refuted.Reason);
                }
                return new VerifiedCase(isProven, isRefuted, true, item.ExpectedException != null, null);
            }, cancellationToken).ConfigureAwait(false);

            for (var index = 0; index < verified.Length; index++)
            {
                var outcome = verified[index];
                if (outcome.Proven)
                { nativeProofs++; }
                if (outcome.Refuted)
                { nativeRefutations++; }
                if (outcome.FailureDetail != null)
                {
                    if (failures.Count < FuzzRunner.MaximumRetainedFailures)
                    {
                        var reproducer = members[index] + "\n// inputs: " + JsonSerializer.Serialize(prepared[index].NativeArguments);
                        failures.Add(new(offset + index, seed, "total-program", reproducer, reproducer, outcome.FailureDetail));
                    }
                    continue;
                }
                if (outcome.Agreed)
                { agreements++; }
                if (outcome.ExceptionalExit)
                { exceptionalExits++; }
            }
        }
        finally
        { assemblyContext.Unload(); }
    }
}
