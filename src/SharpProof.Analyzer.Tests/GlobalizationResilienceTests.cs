using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Analyzer.Test;

[TestFixture]
[NonParallelizable]
public sealed class GlobalizationResilienceTests
{
    private const string UnicodeFilePath = "Jörg 山田/my project/Program.cs";

    private static readonly ImmutableArray<string> ExpectedConfigErrorIds = ["SP0025"];

    private static readonly ImmutableArray<string> TestedCultures =
    [
        string.Empty, // CultureInfo.InvariantCulture
        "tr-TR",      // Turkish dotted/dotless I
        "de-DE",      // Comma decimal separator
        "ar-SA",      // Non-Gregorian UmAlQuraCalendar / RTL
        "th-TH"       // Non-Gregorian ThaiBuddhistCalendar
    ];

    private const string MultiFeatureSource = """
        using System;
        using SharpProof.Attributes;

        public interface IService
        {
            int Transform(int value);
        }

        [ContractFor(typeof(IService))]
        public static class ServiceContracts
        {
            public static int Transform(IService self, int value)
            {
                Contract.Requires(value >= -10 && value <= 100);
                Contract.Ensures(Contract.Result<int>() >= -10);
                throw new NotImplementedException();
            }
        }

        public static class Subject
        {
            public static int Mutated;

            [EnforcePure]
            public static int ImpureIncrement(int value)
            {
                Mutated += value;
                return Mutated;
            }

            [ZeroAllocations]
            public static int[] AllocatesArray(int size)
            {
                Contract.Requires(size >= 0);
                return new int[size];
            }

            [AllowedCapabilities(SharpProofCapability.None)]
            public static void WritesConsole()
            {
                Console.WriteLine("hello");
            }

            [EffectContract(SharpProofEffect.None, Complete = true)]
            public static object ExceedsEffectContract()
            {
                return new object();
            }

            public static int RequirePositive([InRange(1, 100)] int value)
            {
                Contract.Requires(value > 0);
                return value;
            }

            public static int ViolatesPrecondition()
            {
                var negative = -5;
                var ratio = 1.5;
                return ratio > 0.0 ? RequirePositive(negative) : 1;
            }

            [SharpProofSuppress("")]
            public static int InvalidSuppression() => 0;
        }
        """;

    [Test]
    public async Task AnalyzerProducesCultureInvariantDiagnosticsAcrossLocalesAndUnicodePaths()
    {
        var enabledIds = ImmutableArray.Create(
            "SP0002", "SP0016", "SP0024", "SP0025", "SP0027", "SP0045", "SP0052");

        var baseline = await RunUnderCultureAsync(
            CultureInfo.InvariantCulture,
            () => AnalyzeSnapshotAsync(MultiFeatureSource, enabledIds, UnicodeFilePath, profile: "strict", features: "all"));

        Assert.That(baseline, Is.Not.Empty);
        Assert.That(baseline.Select(static item => item.Id), Does.Contain("SP0002"));
        Assert.That(baseline.Select(static item => item.Id), Does.Contain("SP0024"));
        Assert.That(baseline.Select(static item => item.Id), Does.Contain("SP0027"));
        Assert.That(baseline.Select(static item => item.Id), Does.Contain("SP0045"));
        Assert.That(baseline.Select(static item => item.Id), Does.Contain("SP0052"));

        foreach (var cultureName in TestedCultures.Skip(1))
        {
            var culture = TryGetCulture(cultureName);
            if (culture is null)
            {
                continue;
            }

            var actual = await RunUnderCultureAsync(
                culture,
                () => AnalyzeSnapshotAsync(MultiFeatureSource, enabledIds, UnicodeFilePath, profile: "strict", features: "all"));

            Assert.That(actual, Is.EqualTo(baseline),
                $"Analyzer diagnostics differed under culture '{cultureName}'.");
        }
    }

    [Test]
    public async Task AnalyzerOptionParsingRemainsInvariantUnderTurkishAndOtherCultures()
    {
        const string simpleSource = """
            using SharpProof.Attributes;
            public static class ConfigSubject
            {
                [EnforcePure]
                public static int Identity(int x) => x;
            }
            """;

        var enabledIds = ImmutableArray.Create("SP0002", "SP0025");

        // Exercise Turkish dotted/dotless 'I' / 'i' in option keywords ("STRICT", "ADVISORY", "INVALID").
        var validBaseline = await RunUnderCultureAsync(
            CultureInfo.InvariantCulture,
            () => AnalyzeSnapshotAsync(simpleSource, enabledIds, UnicodeFilePath, profile: "STRICT", features: "ALL"));
        var invalidBaseline = await RunUnderCultureAsync(
            CultureInfo.InvariantCulture,
            () => AnalyzeSnapshotAsync(simpleSource, enabledIds, UnicodeFilePath, profile: "INVALID_PROFILE", features: "ALL"));

        Assert.That(validBaseline, Is.Empty);
        Assert.That(invalidBaseline.Select(static item => item.Id), Is.EqualTo(ExpectedConfigErrorIds));

        foreach (var cultureName in TestedCultures.Skip(1))
        {
            var culture = TryGetCulture(cultureName);
            if (culture is null)
            {
                continue;
            }

            var validActual = await RunUnderCultureAsync(
                culture,
                () => AnalyzeSnapshotAsync(simpleSource, enabledIds, UnicodeFilePath, profile: "STRICT", features: "ALL"));
            var invalidActual = await RunUnderCultureAsync(
                culture,
                () => AnalyzeSnapshotAsync(simpleSource, enabledIds, UnicodeFilePath, profile: "INVALID_PROFILE", features: "ALL"));

            Assert.That(validActual, Is.EqualTo(validBaseline),
                $"Valid option parsing differed under culture '{cultureName}'.");
            Assert.That(invalidActual, Is.EqualTo(invalidBaseline),
                $"Invalid option reporting differed under culture '{cultureName}'.");
        }
    }

    [Test]
    public async Task CompilerCollectorProducesCultureInvariantManifestWithUnicodePaths()
    {
        const string collectorSource = """
            using SharpProof.Attributes;
            public static class CollectorSubject
            {
                public static int DoublePositive(int value)
                {
                    Contract.Requires(value >= 0 && value <= 1000);
                    Contract.Ensures(Contract.Result<int>() == value * 2);
                    return value * 2;
                }
            }
            """;

        var baselineHash = await RunUnderCultureAsync(
            CultureInfo.InvariantCulture,
            () => CollectManifestSnapshotAsync(collectorSource, UnicodeFilePath));

        Assert.That(baselineHash.ClaimCount, Is.EqualTo(1));
        Assert.That(
            baselineHash.CapturedPaths.Any(static path => path.EndsWith(UnicodeFilePath, StringComparison.Ordinal)),
            Is.True,
            "Captured paths should preserve the Unicode file path suffix: " + string.Join(", ", baselineHash.CapturedPaths));

        foreach (var cultureName in TestedCultures.Skip(1))
        {
            var culture = TryGetCulture(cultureName);
            if (culture is null)
            {
                continue;
            }

            var actual = await RunUnderCultureAsync(
                culture,
                () => CollectManifestSnapshotAsync(collectorSource, UnicodeFilePath));

            Assert.That(actual.ClaimCount, Is.EqualTo(baselineHash.ClaimCount),
                $"Collected claim count differed under culture '{cultureName}'.");
            Assert.That(actual.CapturedPaths, Is.EqualTo(baselineHash.CapturedPaths),
                $"Captured paths differed under culture '{cultureName}'.");
        }
    }

    private static async Task<ImmutableArray<DiagnosticSnapshot>> AnalyzeSnapshotAsync(
        string source,
        ImmutableArray<string> enabledIds,
        string filePath,
        string profile,
        string features)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            source,
            mode: null,
            enabledIds: enabledIds,
            profile: profile,
            features: features,
            filePath: filePath).ConfigureAwait(false);

        return
        [
            .. diagnostics
                .OrderBy(static d => d.Id, StringComparer.Ordinal)
                .ThenBy(static d => d.Location.SourceSpan.Start)
                .ThenBy(static d => d.GetMessage(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .Select(static d => new DiagnosticSnapshot(
                    d.Id,
                    d.Location.GetLineSpan().Path,
                    d.Location.GetLineSpan().StartLinePosition.Line,
                    d.GetMessage(CultureInfo.InvariantCulture)))
        ];
    }

    private static Task<CollectorSnapshot> CollectManifestSnapshotAsync(string source, string filePath)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), filePath);
        var compilation = CSharpCompilation.Create(
            "GlobalizationCollectorFixture",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        using var peStream = new MemoryStream();
        Assert.That(compilation.Emit(peStream).Success, Is.True);

        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, TestContext.CurrentContext.CancellationToken).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/workspace/Jörg 山田/my project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            64,
            TestContext.CurrentContext.CancellationToken);

        return Task.FromResult(new CollectorSnapshot(
            artifact.Manifest.Claims.Length,
            [.. artifact.Compilation.SyntaxTrees.Select(static item => item.Path)]));
    }

    private static CultureInfo? TryGetCulture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static async Task<T> RunUnderCultureAsync<T>(CultureInfo culture, Func<Task<T>> action)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            return await action().ConfigureAwait(false);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private sealed record DiagnosticSnapshot(string Id, string Path, int Line, string Message);
    private sealed record CollectorSnapshot(int ClaimCount, ImmutableArray<string> CapturedPaths);
}
