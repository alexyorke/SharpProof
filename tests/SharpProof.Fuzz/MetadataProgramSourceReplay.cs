using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Fuzz;

internal sealed record MetadataProgramSourceCase(string LibraryMember, string SourceMember, object Input)
{
    public string LibraryMember { get; init; } = LibraryMember ?? throw new System.ArgumentNullException(nameof(LibraryMember));
    public string SourceMember { get; init; } = SourceMember ?? throw new System.ArgumentNullException(nameof(SourceMember));
    public object Input { get; init; } = Input ?? throw new System.ArgumentNullException(nameof(Input));
}

internal sealed record MetadataProgramSourceResult(int Cases, int Agreements, int NativeProofs,
    int NativeRefutations, ImmutableArray<FuzzFailure> Failures)
{
    public ImmutableArray<FuzzFailure> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;
}

internal sealed record MetadataCallablePremise(string CallableId, bool HasTotal, bool HasResult)
{
    public string CallableId { get; init; } = CallableId ?? throw new System.ArgumentNullException(nameof(CallableId));
}

internal sealed record MetadataSourceCompilationResult(Type Subject,
    ImmutableArray<CompilerCallablePreparation> Preparations, long ArtifactStartTimestamp)
{
    public Type Subject { get; init; } = Subject ?? throw new ArgumentNullException(nameof(Subject));
    public ImmutableArray<CompilerCallablePreparation> Preparations { get; init; } = Preparations.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(Preparations)) : Preparations;
    internal ImmutableArray<MetadataCallablePremise> Premises =>
        [.. Preparations.Select(item => new MetadataCallablePremise(item.Entry.CallableId,
            item.Total != null, item.Total?.Result != null))];
}

internal sealed class MetadataSourceCompilation : IDisposable
{
    private readonly DirectoryInfo directory;
    private readonly AssemblyLoadContext runtime;
    private readonly ImmutableArray<string> libraryMembers;
    private readonly ImmutableArray<string> sourceMembers;
    private MemoryStream? libraryImage;
    private MemoryStream? sourceImage;

    internal MetadataSourceCompilation(ImmutableArray<MetadataProgramSourceCase> cases)
    {
        if (cases.IsDefault)
        { throw new ArgumentNullException(nameof(cases)); }
        libraryMembers = cases.Select(item => item.LibraryMember).ToImmutableArray();
        sourceMembers = cases.Select(item => item.SourceMember).ToImmutableArray();
        directory = Directory.CreateTempSubdirectory("sharpproof-metadata-fuzz-");
        runtime = new("MetadataProgramFuzz", isCollectible: true);
    }

    internal async Task<MetadataSourceCompilationResult> CompileAsync(CancellationToken cancellationToken,
        Action<string, long>? timingSink = null)
    {
        var stage = Stopwatch.StartNew();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release, deterministic: true);
        var librarySource = "public static class MetadataLibrary { " + string.Join("\n", libraryMembers) + " }";
        var library = CSharpCompilation.Create("MetadataLibrary", [Parse(librarySource, "Library.cs")],
            TestMetadataReferences.SortedDistinctPlatform, options);
        libraryImage = MetadataProgramDifferentialOracle.Emit(library, cancellationToken);
        var imagePath = Path.Combine(directory.FullName, "MetadataLibrary.dll");
        await File.WriteAllBytesAsync(imagePath, libraryImage.GetBuffer().AsMemory(0, checked((int)libraryImage.Length)), cancellationToken);
        runtime.LoadFromStream(libraryImage);
        var source = "using SharpProof.Attributes; public static class MetadataSubject { " + string.Join("\n", sourceMembers) + " }";
        var compilation = CSharpCompilation.Create("MetadataSubject", [Parse(source, Path.Combine(directory.FullName, "Subject.cs"))],
            TestMetadataReferences.WithAdditionalPaths([typeof(SharpProof.Attributes.Contract).Assembly.Location], sort: true)
                .Add(MetadataReference.CreateFromFile(imagePath)), options);
        sourceImage = MetadataProgramDifferentialOracle.Emit(compilation, cancellationToken);
        var subject = runtime.LoadFromStream(sourceImage).GetType("MetadataSubject")!;
        timingSink?.Invoke("compile", stage.ElapsedMilliseconds);
        var artifactStartTimestamp = Stopwatch.GetTimestamp();
        var artifact = CompilerManifestArtifactProducer.Create(compilation, directory.FullName, "net9.0",
            WorkerFeatureSet.All, new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth, cancellationToken);
        CompilerManifestArtifactJson.DeserializePrepared(CompilerManifestArtifactJson.SerializeProducerValidated(artifact, cancellationToken), out var preparations, cancellationToken);
        return new(subject, preparations, artifactStartTimestamp);
        SyntaxTree Parse(string text, string path)
        {
            path = RepositoryParameterGuard.NotNull(path, nameof(path));
            text = RepositoryParameterGuard.NotNull(text, nameof(text));
            return CSharpSyntaxTree.ParseText(text,
                new CSharpParseOptions(LanguageVersion.CSharp12), path, cancellationToken: cancellationToken);
        }
    }

    public void Dispose()
    {
        sourceImage?.Dispose();
        libraryImage?.Dispose();
        runtime.Unload();
        directory.Delete(recursive: true);
    }
}

internal sealed class MetadataProgramSourceReplay
{
    private readonly int seed;
    private readonly Action<string, long>? timingSink;
    private readonly int maximumParallelism;
    private readonly ImmutableArray<FuzzFailure>.Builder failures = ImmutableArray.CreateBuilder<FuzzFailure>();
    private int totalCases;
    private int agreements;
    private int proofs;
    private int refutations;

    internal MetadataProgramSourceReplay(int seed, Action<string, long>? timingSink = null,
        int maximumParallelism = FuzzOptions.DefaultMaximumParallelism)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumParallelism, 1);
        ContainerNativeLibrary.InstallZ3ResolverRequired(typeof(Microsoft.Z3.Context).Assembly);
        this.seed = seed;
        this.timingSink = timingSink;
        this.maximumParallelism = maximumParallelism;
    }

    private sealed record PreparedMetadataCase(
        string Name,
        IrVarId? ParameterEntry,
        PassiveCallableCandidate? Candidate,
        string? EarlyFailure)
    {
        public string Name { get; init; } = Name ?? throw new ArgumentNullException(nameof(Name));
    }

    private readonly record struct VerifiedMetadataCase(
        bool Proven,
        bool Refuted,
        bool Agreed,
        string? FailureDetail);

    internal MetadataProgramSourceResult Result => new(totalCases, agreements, proofs,
        refutations, failures.ToImmutable());

    internal async Task CompareBatchAsync(ImmutableArray<MetadataProgramSourceCase> cases,
        int offset, CancellationToken cancellationToken)
    {
        if (cases.IsDefault)
        { throw new ArgumentNullException(nameof(cases)); }
        var count = cases.Length;
        var libraryMembers = cases.Select(item => item.LibraryMember).ToImmutableArray();
        var sourceMembers = cases.Select(item => item.SourceMember).ToImmutableArray();
        var inputs = cases.Select(item => item.Input).ToImmutableArray();
        totalCases += count;
        using var actual = new MetadataSourceCompilation(cases);
        var compiled = await actual.CompileAsync(cancellationToken, timingSink);
        var subject = compiled.Subject;
        var preparations = compiled.Preparations;
        if (preparations.Length != count)
        { throw new InvalidOperationException("Metadata case universe does not match collected callables."); }
        var byMethodNameBuilder = ImmutableDictionary.CreateBuilder<string, CompilerCallablePreparation>(StringComparer.Ordinal);
        foreach (var item in preparations)
        {
            const string prefix = "MetadataSubject.";
            var start = item.Entry.CallableId.IndexOf(prefix, StringComparison.Ordinal);
            var end = start >= 0 ? item.Entry.CallableId.IndexOf('(', start + prefix.Length) : -1;
            if (start >= 0 && end > start + prefix.Length)
            {
                byMethodNameBuilder.Add(item.Entry.CallableId.Substring(start + prefix.Length, end - (start + prefix.Length)), item);
            }
        }
        var byMethodName = byMethodNameBuilder.ToImmutable();
        timingSink?.Invoke("artifact", (long)Stopwatch.GetElapsedTime(compiled.ArtifactStartTimestamp).TotalMilliseconds);
        var stage = Stopwatch.StartNew();
        var preparedBuilder = ImmutableArray.CreateBuilder<PreparedMetadataCase>(count);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = "Target" + (offset + index).ToString(CultureInfo.InvariantCulture);
            var preparation = byMethodName[name];
            if (preparation.Total is not { } total || total.Result is null)
            {
                preparedBuilder.Add(new(name, default, null, name + ": incomplete metadata artifact"));
                continue;
            }
            object? observed;
            var method = subject.GetMethod(name)
                ?? throw new InvalidOperationException("Compiled metadata subject lacks method " + name + ".");
            try
            { observed = method.Invoke(null, [inputs[index]]); }
            catch (TargetInvocationException exception)
            {
                preparedBuilder.Add(new(name, default, null, name + ": unexpected compiled fault " + exception.InnerException?.GetType().Name));
                continue;
            }
            var factory = total.Program.Factory;
            var parameter = total.Parameters.Single();
            var entriesBuilder = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
            entriesBuilder[parameter.Entry] = TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(parameter.Entry).Type, inputs[index], TotalProgramDifferentialOracle.CreateAliases());
            var entries = entriesBuilder.ToImmutable();
            var expected = TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(total.Result!.Value).Type, observed, TotalProgramDifferentialOracle.CreateAliases());
            var execution = new IrProgramInterpreter(factory).Execute(total.Program, entries, maximumSteps: FuzzExecutionDefaults.MaximumReplaySteps, cancellationToken: cancellationToken);
            if (execution.Status != IrProgramExecutionStatus.Returned || execution.ConsumedApproximation ||
                !TotalProgramDifferentialOracle.Equal(execution.ReturnValue!, expected))
            {
                preparedBuilder.Add(new(name, default, null, name + ": compiled/original disagreement"));
                continue;
            }
            var site = factory.CreateOperation("metadata-fuzz-postcondition");
            var goal = factory.Binary(IrBinaryOperator.Equal, factory.Variable(total.Result.Value), TotalProgramDifferentialOracle.Term(factory, expected));
            var candidate = new PassiveCallableCandidate(name, total.Program,
                [new(parameter.Entry, parameter.Current, parameter.Old)], total.Result,
                [new(factory.Binary(IrBinaryOperator.Equal, factory.Variable(parameter.Entry), TotalProgramDifferentialOracle.Term(factory, entries[parameter.Entry])), factory.Boolean(true), site)],
                [new(goal, factory.Boolean(true), site), new(factory.Unary(IrUnaryOperator.Not, goal), factory.Boolean(true), site)]);
            preparedBuilder.Add(new(name, parameter.Entry, candidate, null));
        }

        var prepared = preparedBuilder.MoveToImmutable();
        var verified = await FuzzRunner.RunIndexedAsync(prepared.Length, maximumParallelism, async (index, token) =>
        {
            var item = prepared[index];
            if (item.EarlyFailure != null)
            {
                return new VerifiedMetadataCase(false, false, false, item.EarlyFailure);
            }
            if (!PassiveCallableVcBuilder.TryBuild(item.Candidate!, out var plan, out var reason, token))
            {
                return new VerifiedMetadataCase(false, false, false, item.Name + ": native admission " + reason);
            }
            using var solver = new PassiveCallableSolver(plan!);
            var proven = await solver.VerifyEnsuresAsync(0, token).ConfigureAwait(false);
            var refuted = await solver.VerifyEnsuresAsync(1, token).ConfigureAwait(false);
            var isProven = proven.Outcome is ProvenOutcome;
            var isRefuted = refuted.Outcome is RefutedOutcome;
            if (!isProven || !isRefuted ||
                item.ParameterEntry is not { } parameterEntry ||
                refuted.EntryModel.Count != 1 || !refuted.EntryModel.ContainsKey(parameterEntry))
            {
                return new VerifiedMetadataCase(isProven, isRefuted, false, item.Name + ": native agreement " + proven.Reason + "/" + refuted.Reason);
            }
            return new VerifiedMetadataCase(isProven, isRefuted, true, null);
        }, cancellationToken).ConfigureAwait(false);

        for (var index = 0; index < verified.Length; index++)
        {
            var outcome = verified[index];
            if (outcome.Proven)
            { proofs++; }
            if (outcome.Refuted)
            { refutations++; }
            if (outcome.FailureDetail != null)
            {
                if (failures.Count < FuzzRunner.MaximumRetainedFailures)
                {
                    var reproducer = libraryMembers[index] + "\n" + sourceMembers[index] + "\n// input: " + JsonSerializer.Serialize(inputs[index]);
                    failures.Add(new(offset + index, seed, "metadata-program", reproducer, reproducer, outcome.FailureDetail));
                }
                continue;
            }
            if (outcome.Agreed)
            { agreements++; }
        }
        timingSink?.Invoke("verification", stage.ElapsedMilliseconds);
    }
}
