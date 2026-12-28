using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerCollector;
using SharpProof.Testing;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class IdeEditingResilienceTests
{
    private static readonly ImmutableArray<(string Name, string Source)> BrokenSyntaxFixtures =
    [
        (
            "HalfTypedMethod",
            """
            using SharpProof.Attributes;
            public static class HalfTyped
            {
                public static int Compute(int x)
                {
                    Contract.Requires(x >
            """
        ),
        (
            "MissingBracesAndSemicolons",
            """
            using SharpProof.Attributes;
            public class MissingDelimiters
            {
                [EnforcePure]
                public int Calc(int a, int b)
                {
                    var sum = a + b
                    return sum +
            """
        ),
        (
            "BrokenAttributes",
            """
            using SharpProof.Attributes;
            public static class BrokenAttrs
            {
                [EnforcePure(
                [AllowedCapabilities(SharpProofCapability.
                [InRange(1,
                [EffectContract(SharpProofEffect.
                [ZeroAllocations(]
                public static int Run(int x) => x;
            }
            """
        ),
        (
            "IncompleteContractIntrinsics",
            """
            using SharpProof.Attributes;
            public static class IncompleteContracts
            {
                public static int Work(int x, out int y)
                {
                    Contract.Requires(
                    Contract.Ensures(Contract.Result<
                    Contract.Ensures(Contract.Old(
                    Contract.Ensures(Contract.ValueAtReturn(out
                    Contract.Assume(
                    y = x;
                    return x;
                }
            }
            """
        ),
        (
            "UnresolvedTypesAndMissingUsings",
            """
            public static class Unresolved
            {
                [EnforcePure]
                [AllowedExceptions(typeof(DoesNotExistException))]
                public static MissingReturnType Process(UnknownParam input)
                {
                    Contract.Requires(input.Value > 0);
                    Contract.Ensures(Contract.Result<MissingReturnType>() != null);
                    return new MissingReturnType(input);
                }
            }
            """
        ),
        (
            "BrokenContractForCompanion",
            """
            using SharpProof.Attributes;
            public interface IBrokenTarget
            {
                int Run(int x);
                int Run(int x); // duplicate
            }
            [ContractFor(typeof(
            public class BrokenCompanion
            {
                public static int Run(IBrokenTarget self, int x)
                {
                    Contract.Requires(x > 0
            """
        ),
        (
            "MalformedXmlDocComments",
            """
            using SharpProof.Attributes;
            public static class MalformedDocs
            {
                /// <param name="page">Must be > 0 and < 100
                /// <returns>Unclosed
                public static int Get([InRange(1, 50)] int page) => page
            }
            """
        ),
        ("EmptyAndWhitespaceOnly", "   \n\t\n   "),
        ("GibberishTokens", "public static {{{ [ContractFor(typeof(int] ))) Contract.Requires(;;;"),
    ];

    [Test]
    public async Task SharpProofAnalyzerDoesNotThrowOnBrokenOrIncompleteSyntaxTrees()
    {
        var analyzer = new SharpProofAnalyzer();
        foreach (var (name, source) in BrokenSyntaxFixtures)
        {
            var compilation = CreateCompilation(source, name + ".cs");
            var diagnostics = await RunAnalyzerWithoutThrowingAsync(compilation, analyzer, TestContext.CurrentContext.CancellationToken);

            Assert.That(
                diagnostics.Where(static d => d.Id == "AD0001"),
                Is.Empty,
                $"SharpProofAnalyzer threw an unhandled exception (AD0001) on fixture '{name}': "
                    + string.Join(Environment.NewLine, diagnostics.Where(static d => d.Id == "AD0001"))
            );
        }
    }

    [Test]
    public async Task CompilerCollectorAnalyzerDoesNotThrowOnBrokenOrIncompleteSyntaxTrees()
    {
        var analyzer = new FinalCompilationCollectorAnalyzer();
        foreach (var (name, source) in BrokenSyntaxFixtures)
        {
            var compilation = CreateCompilation(source, name + ".cs");
            var diagnostics = await RunAnalyzerWithoutThrowingAsync(compilation, analyzer, TestContext.CurrentContext.CancellationToken);

            Assert.That(
                diagnostics.Where(static d => d.Id == "AD0001"),
                Is.Empty,
                $"FinalCompilationCollectorAnalyzer threw an unhandled exception (AD0001) on fixture '{name}': "
                    + string.Join(Environment.NewLine, diagnostics.Where(static d => d.Id == "AD0001"))
            );
        }
    }

    [Test]
    public async Task AnalyzersRespectPreCancelledTokensWithoutUnhandledExceptions()
    {
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);

        foreach (var analyzer in new DiagnosticAnalyzer[] { new SharpProofAnalyzer(), new FinalCompilationCollectorAnalyzer() })
        {
            foreach (var (name, source) in BrokenSyntaxFixtures.Take(4))
            {
                var compilation = CreateCompilation(source, name + ".cs");
                var withAnalyzers = compilation.WithAnalyzers([analyzer]);
                try
                {
                    var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(canceled.Token).ConfigureAwait(false);
                    Assert.That(
                        diagnostics.Where(static d => d.Id == "AD0001"),
                        Is.Empty,
                        $"{analyzer.GetType().Name} reported AD0001 on canceled fixture '{name}'."
                    );
                }
                catch (OperationCanceledException)
                {
                    // Expected standard Roslyn cancellation path.
                }
            }
        }
    }

    private static CSharpCompilation CreateCompilation(string source, string filePath)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview, documentationMode: DocumentationMode.Parse),
            filePath
        );
        return CSharpCompilation.Create(
            "IdeResilienceFixture",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerWithoutThrowingAsync(
        CSharpCompilation compilation,
        DiagnosticAnalyzer analyzer,
        CancellationToken cancellationToken
    )
    {
        var options = new AnalyzerOptions(
            additionalFiles: [],
            optionsProvider: new DictionaryAnalyzerConfigOptionsProvider(
                ImmutableDictionary<string, string>
                    .Empty.Add("build_property.SharpProofProfile", "strict")
                    .Add("build_property.SharpProofFeatures", "all")
            )
        );
        var withAnalyzers = compilation.WithAnalyzers([analyzer], options);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
    }
}
