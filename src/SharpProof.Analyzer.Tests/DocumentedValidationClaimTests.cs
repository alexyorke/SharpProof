using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationClaimTests
{
    private const string Rule = "SP0061";

    [Test]
    public async Task DocumentedNonNullParameterWithNonNullAttributeIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="name">The name. Must not be null.</param>
                public static int Length([NonNull] string name) => name.Length;
            }
            """,
            DocumentedValidationSidecar.NonNull("name", "The name. Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedNonNullParameterWithoutDeclarationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="name">The name. Must not be null.</param>
                public static int Length(string name) => name.Length;
            }
            """,
            DocumentedValidationSidecar.NonNull("name", "The name. Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'name' is documented as 'Must not be null', but neither a NonNull attribute"
        );
    }

    [Test]
    public async Task DocumentedNonNullParameterWithPrologueNullTestIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="name">Must not be null.</param>
                public static int Length(string name) {
                    Contract.Requires(name != null);
                    return name.Length;
                }
            }
            """,
            DocumentedValidationSidecar.NonNull("name", "Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedNonNullParameterWithPatternNullTestIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="name">Must not be null.</param>
                public static int Length(string name) {
                    Contract.Requires(name is not null);
                    return name.Length;
                }
            }
            """,
            DocumentedValidationSidecar.NonNull("name", "Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedRangeMatchedByInRangeIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Page number. Must be between 1 and 100.</param>
                public static int Get([InRange(1, 100)] int page) => page;
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Page number. Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedRangeWiderThanInRangeIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get([InRange(1, 50)] int page) => page;
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "documented as 'Must be between 1 and 100', but its declarations and runtime guards admit 1 through 50"
        );
    }

    [Test]
    public async Task DocumentedRangeMatchedByPrologueConjunctionIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100 inclusive.</param>
                public static int Get(int page) {
                    Contract.Requires(page >= 1 && page <= 100);
                    return page;
                }
            }
            """,
            DocumentedValidationSidecar.Interval(
                "page",
                "Must be between 1 and 100 inclusive.",
                1,
                100,
                "Must be between 1 and 100 inclusive"
            )
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedRangeWithConstantOnTheLeftIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) {
                    Contract.Requires(1 <= page && 100 >= page);
                    return page;
                }
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedRangeWithOnlyALowerPrologueBoundIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) {
                    Contract.Requires(page >= 1);
                    return page;
                }
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit at least 1");
    }

    [Test]
    public async Task DocumentedRangeWithoutAnyDeclarationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) => page;
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "neither a Positive or InRange attribute, a Contract.Requires clause, nor a runtime guard bounds it"
        );
    }

    [Test]
    public async Task DocumentedPositiveMatchedByPositiveAttributeIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="count">Must be positive.</param>
                public static int Repeat([Positive] int count) => count;
            }
            """,
            DocumentedValidationSidecar.Interval("count", "Must be positive.", 1, null, "Must be positive")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedPositiveMatchedByPrologueIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="count">Must be greater than zero.</param>
                public static int Repeat(int count) {
                    Contract.Requires(count > 0);
                    return count;
                }
            }
            """,
            DocumentedValidationSidecar.Interval("count", "Must be greater than zero.", 1, null, "Must be greater than zero")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedAtLeastAndAtMostAreMatchedByPrologue()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="value">Must be at least 2. Must be at most 9.</param>
                public static int Digit(int value) {
                    Contract.Requires(value >= 2);
                    Contract.Requires(value <= 9);
                    return value;
                }
            }
            """,
            DocumentedValidationSidecar.Interval("value", "Must be at least 2. Must be at most 9.", 2, null, "Must be at least 2"),
            DocumentedValidationSidecar.Interval("value", "Must be at least 2. Must be at most 9.", null, 9, "Must be at most 9")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedRangeAgainstAnUnreadableClauseIsSilent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="name">Must not be null.</param>
                public static int Length(string name) {
                    Contract.Requires(Check(name));
                    return name.Length;
                }
                private static bool Check(string value) => value is not null;
            }
            """,
            DocumentedValidationSidecar.NonNull("name", "Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ProseWithoutAnAcceptedEntryIsNotCompared()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="name">Must not be null or empty.</param>
                /// <param name="page">Must be between 1 and 100 exclusive.</param>
                public static int Get(string name, int page) => page;
            }
            """
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task RangeClaimsOnANonIntegralParameterAreNotCompared()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="ratio">Must be between 0 and 1.</param>
                public static double Scale(double ratio) => ratio;
            }
            """,
            DocumentedValidationSidecar.Interval("ratio", "Must be between 0 and 1.", 0, 1, "Must be between 0 and 1")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AContradictoryAcceptedRangeIsNotCompared()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 5 and 1.</param>
                public static int Get([InRange(1, 2)] int page) => page;
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 5 and 1.", 5, 1, "Must be between 5 and 1")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ACompanionContractIsNotComparedWithTheTargetDocumentation()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) => page;
            }
            [ContractFor(typeof(Fixture))]
            public static class FixtureContracts {
                public static int Get(int page) {
                    Contract.Requires(page >= 1 && page <= 100);
                    return page;
                }
            }
            """,
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ARefParameterIsNotCompared()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="count">Must be positive.</param>
                public static void Adjust(ref int count) => count++;
            }
            """,
            DocumentedValidationSidecar.Interval("count", "Must be positive.", 1, null, "Must be positive")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedNonNullReturnWithNonNullReturnAttributeIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <returns>The name. Must not be null.</returns>
                [return: NonNull]
                public static string Name() => "x";
            }
            """,
            DocumentedValidationSidecar.NonNull(DocumentationText.ReturnKey, "The name. Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedNonNullReturnWithoutDeclarationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <returns>Must not be null.</returns>
                public static string Name() => "x";
            }
            """,
            DocumentedValidationSidecar.NonNull(DocumentationText.ReturnKey, "Must not be null.", "Must not be null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "The return value of 'Name' is documented as 'Must not be null'");
    }

    [Test]
    public async Task DocumentedReturnLowerBoundMatchedByEnsuresIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <returns>Must be at least 0.</returns>
                public static int Square(int value) {
                    Contract.Ensures(Contract.Result<int>() >= 0);
                    return value * value;
                }
            }
            """,
            DocumentedValidationSidecar.Interval(DocumentationText.ReturnKey, "Must be at least 0.", 0, null, "Must be at least 0")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task DocumentedPositiveReturnWithoutDeclarationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <returns>Must be positive.</returns>
                public static int Square(int value) => value * value;
            }
            """,
            DocumentedValidationSidecar.Interval(DocumentationText.ReturnKey, "Must be positive.", 1, null, "Must be positive")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "no [return: Positive], [return: InRange] attribute or Contract.Ensures bounds it"
        );
    }

    [Test]
    public async Task AdvisoryProfileRunsDocumentationChecksWithoutSharpProofAttributes()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            """
            public static class Fixture {
                /// <param name="name">Must not be null.</param>
                public static int Length(string name) => name.Length;
            }
            """,
            [Rule],
            "advisory",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.NonNull("name", "Must not be null.", "Must not be null"))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
    }

    [Test]
    public async Task ANestedCallablesPostconditionDoesNotBoundTheEnclosingReturn()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <returns>Must be positive.</returns>
                public static int Square(int value) {
                    int Helper() {
                        Contract.Ensures(Contract.Result<int>() > 0);
                        return 1;
                    }
                    return value * value;
                }
            }
            """,
            DocumentedValidationSidecar.Interval(DocumentationText.ReturnKey, "Must be positive.", 1, null, "Must be positive")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [Rule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "no [return: Positive], [return: InRange] attribute or Contract.Ensures bounds it"
        );
    }

    [Test]
    public async Task ASuppressedMethodsDocumentationIsNotChecked()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="value">Must be positive.</param>
                [SharpProofSuppress("Reviewed the documented range.")]
                public static int Square(int value) => value * value;
            }
            """,
            DocumentedValidationSidecar.Interval("value", "Must be positive.", 1, null, "Must be positive")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, params string[] entries)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(source, [Rule], "strict", DocumentedValidationSidecar.File(entries));
    }
}
