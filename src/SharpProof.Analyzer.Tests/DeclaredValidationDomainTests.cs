using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DeclaredValidationDomainTests
{
    private const string MismatchRule = "SP0061";

    [TestCase("ulong", "Contract.Requires(value > 5UL);", 6L, null)]
    [TestCase("ulong", "Contract.Requires(value >= 1);", 1L, null)]
    [TestCase("ulong", "Contract.Requires(value <= 100UL);", null, 100L)]
    [TestCase("char", "Contract.Requires(value > 97);", 98L, null)]
    [TestCase("char", "Contract.Requires(value > 'a');", 98L, null)]
    [TestCase("char", "Contract.Requires(value < 'z');", null, 121L)]
    public void IntegralClauseOnPreviouslyUndomainedTypeReadsExactBounds(string type, string clause, long? lower, long? upper)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public static class Fixture {
                public static {{type}} Get({{type}} value) {
                    {{clause}}
                    return default!;
                }
            }
            """;

        Assert.That(
            Read(source),
            Is.EqualTo(new DeclaredValidation(NonNull: false, Lower: lower, Upper: upper, Unknown: false)));
    }

    [TestCase("int", "Level", 1L)]
    [TestCase("uint", "BigLevel", 5L)]
    public void EnumClauseReadsItsUnderlyingBound(string underlying, string enumName, long expected)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public enum {{enumName}} : {{underlying}} { Low, Medium, High }
            public static class Fixture {
                public static {{enumName}} Get({{enumName}} value) {
                    Contract.Requires(value >= {{enumName}}.Medium);
                    return value;
                }
            }
            """;
        if (enumName == "BigLevel")
        {
            // Medium must be 5 in the uint-backed enum, not the ordinal position.
            source = source.Replace("Low, Medium, High", "Low = 0, Medium = 5, High = 9", StringComparison.Ordinal);
        }

        Assert.That(Read(source), Is.EqualTo(new DeclaredValidation(NonNull: false, Lower: expected, Upper: null, Unknown: false)));
    }

    [Test]
    public void BoundsBeyondLongRangeStayOpaque()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Fixture {
                public static ulong Get(ulong value) {
                    Contract.Requires(value < 18446744073709551615UL);
                    return value;
                }
            }
            """;

        Assert.That(Read(source), Is.EqualTo(DeclaredValidation.Opaque));
    }

    [Test]
    public void ULongBackedEnumClauseStaysOpaque()
    {
        const string source = """
            using SharpProof.Attributes;
            public enum Huge : ulong { Max = 18446744073709551615UL }
            public static class Fixture {
                public static Huge Get(Huge value) {
                    Contract.Requires(value >= Huge.Max);
                    return value;
                }
            }
            """;

        Assert.That(Read(source), Is.EqualTo(DeclaredValidation.Opaque));
    }

    [Test]
    public void BooleanClauseStaysOpaque()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Fixture {
                public static bool Get(bool value) {
                    Contract.Requires(value == true);
                    return value;
                }
            }
            """;

        Assert.That(Read(source), Is.EqualTo(DeclaredValidation.Opaque));
    }

    [TestCase("ulong", "Contract.Requires(value > 5UL);", "at least 6")]
    [TestCase("char", "Contract.Requires(value > 'a');", "at least 98")]
    public async Task UndomainedClauseNowBoundsTheDocumentedClaim(string type, string clause, string admitted)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="value">Any value.</param>
                public static {{type}} Get({{type}} value) {
                    {{clause}}
                    return default!;
                }
            }
            """;

        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [MismatchRule],
            "strict",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.Interval("value", "Any value.", 0, 1000, "Any value")));

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit " + admitted);
    }

    [Test]
    public async Task EnumClauseNowBoundsTheDocumentedClaim()
    {
        const string source = """
            using SharpProof.Attributes;
            public enum Level { Low, Medium, High }
            public static class Fixture {
                /// <param name="value">Any value.</param>
                public static Level Get(Level value) {
                    Contract.Requires(value >= Level.Medium);
                    return value;
                }
            }
            """;

        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [MismatchRule],
            "strict",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.Interval("value", "Any value.", 0, 1000, "Any value")));

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit at least 1");
    }

    private static DeclaredValidation Read(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, [MismatchRule]);
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers("Get").Single();
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(method, null, TestContext.CurrentContext.CancellationToken);
        return new DeclaredValidationReader(compilation, method, resolution).ForParameter(method.Parameters[0]);
    }
}
