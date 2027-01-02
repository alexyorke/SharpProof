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
using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Fuzz;

internal sealed record MetadataProgramFuzzCoverage(int Cases, int Agreements, int NativeProofs,
    int NativeRefutations, int TypeMask, int RecipeMask)
{
    [JsonIgnore]
    public bool HasValidCounts => Cases > 0 && Agreements >= 0 && Agreements <= Cases &&
        NativeProofs >= Agreements && NativeProofs <= Cases && NativeRefutations >= Agreements && NativeRefutations <= Cases &&
        TypeMask is > 0 and <= 1023 && RecipeMask is > 0 and <= 127;
    [JsonIgnore]
    public bool HasExpandedCategories => TypeMask == 1023 && RecipeMask == 127;
}

internal sealed record MetadataProgramFuzzResult(int Cases, int Agreements, int NativeProofs,
    int NativeRefutations, int TypeMask, int RecipeMask, ImmutableArray<FuzzFailure> Failures)
{
    internal MetadataProgramFuzzCoverage Coverage => new(Cases, Agreements, NativeProofs, NativeRefutations, TypeMask, RecipeMask);
    internal bool Passed => Coverage.HasValidCounts && Agreements == Cases && Failures.IsEmpty;
    public ImmutableArray<FuzzFailure> Failures { get; init; } = Failures.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Failures)) : Failures;
}

internal static class MetadataProgramDifferentialOracle
{
    private const int CompilationBatchSize = 280;

    internal static async Task<MetadataProgramFuzzResult> RunAsync(int cases, int seed, CancellationToken cancellationToken,
        Action<string, long>? timingSink = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cases, 1);
        var random = new Random(seed);
        var typeMask = 0;
        var recipeMask = 0;
        var batchCount = (cases + CompilationBatchSize - 1) / CompilationBatchSize;
        var batches = new (int Offset, ImmutableArray<MetadataProgramSourceCase> Cases)[batchCount];
        var batchIndex = 0;
        for (var offset = 0; offset < cases; offset += CompilationBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(CompilationBatchSize, cases - offset);
            var batchBuilder = ImmutableArray.CreateBuilder<MetadataProgramSourceCase>(count);
            for (var index = 0; index < count; index++)
            {
                var ordinal = offset + index;
                var name = ordinal.ToString(CultureInfo.InvariantCulture);
                var typeIndex = ordinal % TotalProgramDifferentialOracle.Types.Length;
                var type = TotalProgramDifferentialOracle.Types[typeIndex];
                var recipe = ordinal / TotalProgramDifferentialOracle.Types.Length % 7;
                typeMask |= 1 << typeIndex;
                recipeMask |= 1 << recipe;
                var input = TotalProgramDifferentialOracle.Input(type, random.NextInt64(), ordinal);
                var expression = type == "bool" ? recipe == 4 ? $"Again{name}(value)" : recipe % 2 == 0 ? "!value" : "value == false" : recipe switch
                {
                    0 => $"unchecked(({type})(value + 1))",
                    1 => $"checked(({type})(value - 1))",
                    2 => $"unchecked(({type})(value * 3))",
                    3 => $"value > 0 ? unchecked(({type})(value + 2)) : unchecked(({type})(value - 2))",
                    4 => $"Again{name}(value)",
                    5 => $"unchecked(({type})(value / (value - value)))",
                    _ => $"unchecked(({type})(value % (value - value)))"
                };
                var libraryMember = $"public static {type} M{name}({type} value) {{ return {expression}; }} " +
                    $"private static {type} Again{name}({type} value) {{ return " +
                    (type == "bool" ? "!value" : $"checked(({type})(value + 1))") + "; }";
                var sourceMember = $"public static {type} Target{name}({type} x) {{ Contract.Ensures(true); " +
                    $"try {{ return MetadataLibrary.M{name}(x); }} catch (System.OverflowException) {{ return x; }} " +
                    "catch (System.DivideByZeroException) { return x; } }";
                batchBuilder.Add(new MetadataProgramSourceCase(libraryMember, sourceMember, input));
            }
            batches[batchIndex++] = (offset, batchBuilder.MoveToImmutable());
        }

        if (batches.Length == 1)
        {
            var replay = new MetadataProgramSourceReplay(seed, timingSink);
            await replay.CompareBatchAsync(batches[0].Cases, batches[0].Offset, cancellationToken).ConfigureAwait(false);
            var single = replay.Result;
            return new(cases, single.Agreements, single.NativeProofs, single.NativeRefutations, typeMask, recipeMask, single.Failures);
        }

        var timingLock = new object();
        Action<string, long>? synchronizedTimingSink = timingSink is null
            ? null
            : (stage, elapsed) =>
            {
                lock (timingLock)
                {
                    timingSink(stage, elapsed);
                }
            };
        var compiledBatches = new MetadataProgramSourceReplay.CompiledMetadataBatch?[batches.Length];
        try
        {
            var compiled = await FuzzRunner.RunIndexedAsync(batches.Length, async (index, token) =>
            {
                var batch = batches[index];
                return await MetadataProgramSourceReplay.CompileBatchAsync(
                    batch.Cases, batch.Offset, synchronizedTimingSink, token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            for (var index = 0; index < compiled.Length; index++)
            {
                compiledBatches[index] = compiled[index];
            }

            var verified = await MetadataProgramSourceReplay.VerifyBatchesAsync(
                compiled, synchronizedTimingSink, cancellationToken).ConfigureAwait(false);

            var agreements = 0;
            var nativeProofs = 0;
            var nativeRefutations = 0;
            var failures = ImmutableArray.CreateBuilder<FuzzFailure>();
            var globalIndex = 0;
            for (var batchIdx = 0; batchIdx < compiled.Length; batchIdx++)
            {
                var batch = compiled[batchIdx];
                for (var localIdx = 0; localIdx < batch.Cases.Length; localIdx++)
                {
                    var outcome = verified[globalIndex++];
                    if (outcome.Proven)
                    { nativeProofs++; }
                    if (outcome.Refuted)
                    { nativeRefutations++; }
                    if (outcome.FailureDetail != null)
                    {
                        if (failures.Count < FuzzRunner.MaximumRetainedFailures)
                        {
                            var sourceCase = batch.Cases[localIdx];
                            var reproducer = sourceCase.LibraryMember + "\n" + sourceCase.SourceMember + "\n// input: " + System.Text.Json.JsonSerializer.Serialize(sourceCase.Input);
                            failures.Add(new(batch.Offset + localIdx, seed, "metadata-program", reproducer, reproducer, outcome.FailureDetail));
                        }
                        continue;
                    }
                    if (outcome.Agreed)
                    { agreements++; }
                }
            }
            return new(cases, agreements, nativeProofs, nativeRefutations, typeMask, recipeMask, failures.ToImmutable());
        }
        finally
        {
            foreach (var item in compiledBatches)
            {
                item?.Dispose();
            }
        }

    }

    internal static MemoryStream Emit(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        var (image, result) = GeneratedCompilationEmitter.Emit(compilation, cancellationToken);
        if (!result.Success)
        {
            image.Dispose();
            throw new InvalidOperationException(string.Join("\n", result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        }
        image.Position = 0;
        return image;
    }
}
