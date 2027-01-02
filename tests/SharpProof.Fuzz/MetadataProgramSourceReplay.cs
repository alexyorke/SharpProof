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
    private static readonly ImmutableArray<MetadataReference> SubjectBaseReferences =
        TestMetadataReferences.WithAdditionalPaths([typeof(SharpProof.Attributes.Contract).Assembly.Location], sort: true);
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
            SubjectBaseReferences.Add(MetadataReference.CreateFromFile(imagePath)), options);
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
    private readonly ImmutableArray<FuzzFailure>.Builder failures = ImmutableArray.CreateBuilder<FuzzFailure>();
    private int totalCases;
    private int agreements;
    private int proofs;
    private int refutations;

    internal MetadataProgramSourceReplay(int seed, Action<string, long>? timingSink = null)
    {
        this.seed = seed;
        this.timingSink = timingSink;
    }

    internal readonly record struct VerifiedMetadataCase(
        bool Proven,
        bool Refuted,
        bool Agreed,
        string? FailureDetail);

    internal sealed class CompiledMetadataBatch : IDisposable
    {
        private readonly MetadataSourceCompilation compilation;

        internal CompiledMetadataBatch(
            MetadataSourceCompilation compilation,
            ImmutableArray<MetadataProgramSourceCase> cases,
            int offset,
            Type subject,
            ImmutableDictionary<string, CompilerCallablePreparation> byMethodName)
        {
            this.compilation = compilation;
            Cases = cases;
            Offset = offset;
            Subject = subject;
            ByMethodName = byMethodName;
        }

        internal ImmutableArray<MetadataProgramSourceCase> Cases { get; }
        internal int Offset { get; }
        internal Type Subject { get; }
        internal ImmutableDictionary<string, CompilerCallablePreparation> ByMethodName { get; }

        public void Dispose()
        {
            compilation.Dispose();
        }
    }

    internal static async Task<CompiledMetadataBatch> CompileBatchAsync(
        ImmutableArray<MetadataProgramSourceCase> cases,
        int offset,
        Action<string, long>? timingSink,
        CancellationToken cancellationToken)
    {
        if (cases.IsDefault)
        { throw new ArgumentNullException(nameof(cases)); }
        await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false);
        var actual = new MetadataSourceCompilation(cases);
        try
        {
            var compiled = await actual.CompileAsync(cancellationToken, timingSink).ConfigureAwait(false);
            var preparations = compiled.Preparations;
            if (preparations.Length != cases.Length)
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
            timingSink?.Invoke("artifact", (long)Stopwatch.GetElapsedTime(compiled.ArtifactStartTimestamp).TotalMilliseconds);
            return new CompiledMetadataBatch(actual, cases, offset, compiled.Subject, byMethodNameBuilder.ToImmutable());
        }
        catch
        {
            actual.Dispose();
            throw;
        }
    }

    internal static async Task<ImmutableArray<VerifiedMetadataCase>> VerifyBatchesAsync(
        ImmutableArray<CompiledMetadataBatch> batches,
        Action<string, long>? timingSink,
        CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var batch in batches)
        {
            total += batch.Cases.Length;
        }
        var items = new (CompiledMetadataBatch Batch, int LocalIndex)[total];
        var cursor = 0;
        foreach (var batch in batches)
        {
            for (var localIndex = 0; localIndex < batch.Cases.Length; localIndex++)
            {
                items[cursor++] = (batch, localIndex);
            }
        }
        var stage = Stopwatch.StartNew();
        var verified = await FuzzRunner.RunIndexedAsync(total, (index, token) =>
        {
            var (batch, localIndex) = items[index];
            return VerifySingleAsync(batch, localIndex, token);
        }, cancellationToken).ConfigureAwait(false);
        timingSink?.Invoke("verification", stage.ElapsedMilliseconds);
        return verified;
    }

    private static async ValueTask<VerifiedMetadataCase> VerifySingleAsync(
        CompiledMetadataBatch batch,
        int index,
        CancellationToken token)
    {
        var name = "Target" + (batch.Offset + index).ToString(CultureInfo.InvariantCulture);
        var preparation = batch.ByMethodName[name];
        if (preparation.Total is not { } total || total.Result is null)
        {
            return new VerifiedMetadataCase(false, false, false, name + ": incomplete metadata artifact");
        }
        var input = batch.Cases[index].Input;
        object? observed;
        var method = batch.Subject.GetMethod(name)
            ?? throw new InvalidOperationException("Compiled metadata subject lacks method " + name + ".");
        try
        { observed = method.Invoke(null, [input]); }
        catch (TargetInvocationException exception)
        {
            return new VerifiedMetadataCase(false, false, false, name + ": unexpected compiled fault " + exception.InnerException?.GetType().Name);
        }
        var factory = total.Program.Factory;
        var parameter = total.Parameters.Single();
        var entriesBuilder = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        entriesBuilder[parameter.Entry] = TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(parameter.Entry).Type, input, TotalProgramDifferentialOracle.CreateAliases());
        var entries = entriesBuilder.ToImmutable();
        var expected = TotalProgramDifferentialOracle.Value(factory, factory.GetVariableInfo(total.Result!.Value).Type, observed, TotalProgramDifferentialOracle.CreateAliases());
        var execution = new IrProgramInterpreter(factory).Execute(total.Program, entries, maximumSteps: FuzzExecutionDefaults.MaximumReplaySteps, cancellationToken: token);
        if (execution.Status != IrProgramExecutionStatus.Returned || execution.ConsumedApproximation ||
            !TotalProgramDifferentialOracle.Equal(execution.ReturnValue!, expected))
        {
            return new VerifiedMetadataCase(false, false, false, name + ": compiled/original disagreement");
        }
        var site = factory.CreateOperation("metadata-fuzz-postcondition");
        var goal = factory.Binary(IrBinaryOperator.Equal, factory.Variable(total.Result.Value), TotalProgramDifferentialOracle.Term(factory, expected));
        var candidate = new PassiveCallableCandidate(name, total.Program,
            [new(parameter.Entry, parameter.Current, parameter.Old)], total.Result,
            [new(factory.Binary(IrBinaryOperator.Equal, factory.Variable(parameter.Entry), TotalProgramDifferentialOracle.Term(factory, entries[parameter.Entry])), factory.Boolean(true), site)],
            [new(goal, factory.Boolean(true), site), new(factory.Unary(IrUnaryOperator.Not, goal), factory.Boolean(true), site)]);
        if (!PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var reason, token))
        {
            return new VerifiedMetadataCase(false, false, false, name + ": native admission " + reason);
        }
        using var solver = new PassiveCallableSolver(plan!);
        var proven = await solver.VerifyEnsuresAsync(0, token).ConfigureAwait(false);
        var refuted = await solver.VerifyEnsuresAsync(1, token).ConfigureAwait(false);
        var isProven = proven.Outcome is ProvenOutcome;
        var isRefuted = refuted.Outcome is RefutedOutcome;
        if (!isProven || !isRefuted ||
            refuted.EntryModel.Count != 1 || !refuted.EntryModel.ContainsKey(parameter.Entry))
        {
            return new VerifiedMetadataCase(isProven, isRefuted, false, name + ": native agreement " + proven.Reason + "/" + refuted.Reason);
        }
        return new VerifiedMetadataCase(isProven, isRefuted, true, null);
    }

    internal MetadataProgramSourceResult Result => new(totalCases, agreements, proofs,
        refutations, failures.ToImmutable());

    internal async Task CompareBatchAsync(ImmutableArray<MetadataProgramSourceCase> cases,
        int offset, CancellationToken cancellationToken)
    {
        if (cases.IsDefault)
        { throw new ArgumentNullException(nameof(cases)); }
        totalCases += cases.Length;
        using var batch = await CompileBatchAsync(cases, offset, timingSink, cancellationToken).ConfigureAwait(false);
        var verified = await VerifyBatchesAsync([batch], timingSink, cancellationToken).ConfigureAwait(false);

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
                    var sourceCase = cases[index];
                    var reproducer = sourceCase.LibraryMember + "\n" + sourceCase.SourceMember + "\n// input: " + JsonSerializer.Serialize(sourceCase.Input);
                    failures.Add(new(offset + index, seed, "metadata-program", reproducer, reproducer, outcome.FailureDetail));
                }
                continue;
            }
            if (outcome.Agreed)
            { agreements++; }
        }
    }
}
