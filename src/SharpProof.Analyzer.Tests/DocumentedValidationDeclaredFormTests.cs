using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationDeclaredFormTests
{
    private const string MismatchRule = "SP0061";

    private const string IntBody = """
        using SharpProof.Attributes;
        public static class Fixture {
            /// <param name="value">Any value.</param>
            public static int Get(int value) {
                CONTRACT
                return value;
            }
            private static bool Check(int v) => v > 0;
        }
        """;

    private const string NameBody = """
        using SharpProof.Attributes;
        public static class Fixture {
            /// <param name="name">Any name.</param>
            public static int Get(string name) {
                CONTRACT
                return 0;
            }
        }
        """;

    [TestCase("Contract.Requires(value >= 1);", "at least 1")]
    [TestCase("Contract.Requires(value > 1);", "at least 2")]
    [TestCase("Contract.Requires(value <= 100);", "at most 100")]
    [TestCase("Contract.Requires(value < 100);", "at most 99")]
    [TestCase("Contract.Requires(1 <= value);", "at least 1")]
    [TestCase("Contract.Requires(100 > value);", "at most 99")]
    [TestCase("Contract.Requires(value == 7);", "7 through 7")]
    [TestCase("Contract.Requires(value >= 1 && value <= 100);", "1 through 100")]
    [TestCase("Contract.Requires(value != 3);", null)]
    [TestCase("Contract.Requires(Check(value));", null)]
    [TestCase("Contract.Requires(value >= 1 || value <= -1);", null)]
    [TestCase("Contract.Requires(5 < value);", "at least 6")]
    [TestCase("Contract.Requires(7 == value);", "7 through 7")]
    [TestCase("Contract.Requires((value >= 1));", "at least 1")]
    [TestCase("Contract.Requires(value >= 1); Contract.Requires(value <= 9);", "1 through 9")]
    [TestCase("Contract.Requires(value > 0 && Check(value));", null)]
    [TestCase("Contract.Assume(value > 3);", null)]
    [TestCase("Contract.Requires(!(value < 1));", "at least 1")]
    [TestCase("Contract.Requires(!(value <= 0));", "at least 1")]
    [TestCase("Contract.Requires(!(value > 100));", "at most 100")]
    [TestCase("Contract.Requires(!(value >= 100));", "at most 99")]
    [TestCase("Contract.Requires(!(value != 5));", "5 through 5")]
    [TestCase("Contract.Requires(!(value == 5));", null)]
    [TestCase("Contract.Requires(!!(value >= 1));", "at least 1")]
    [TestCase("Contract.Requires(!(value < 1) && Check(value));", null)]
    [TestCase("Contract.Requires(value == value);", null)]
    [TestCase("Contract.Requires(value is >= 1);", null)]
    [TestCase("Contract.Requires(value == 7 || value == 8);", null)]
    public async Task IntegralRequiresClauseIsReadAsItsDeclaredBounds(string clause, string? admitted)
    {
        var diagnostics = await AnalyzeAsync(IntBody.Replace("CONTRACT", clause, StringComparison.Ordinal), "value", "Any value.");
        if (admitted is null)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit " + admitted);
    }

    [TestCase("Contract.Requires(value > 5UL);", "at least 6")]
    [TestCase("Contract.Requires(value < 10000000000000000000UL);", null)]
    [TestCase("Contract.Requires(value > long.MaxValue);", null)]
    public async Task AnUnsignedRequiresClauseIsReadThroughItsConstant(string clause, string? admitted)
    {
        var source = IntBody
            .Replace("int value", "uint value", StringComparison.Ordinal)
            .Replace("return value;", "return 0;", StringComparison.Ordinal)
            .Replace("CONTRACT", clause, StringComparison.Ordinal);
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");
        if (admitted is null)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit " + admitted);
    }

    [TestCase("Contract.Assume(Check(2));")]
    [TestCase("Contract.Requires(Check(2));")]
    [TestCase("Contract.Ensures(Contract.Result<int>() > 0);")]
    public async Task AClauseThatSaysNothingOfTheParameterDoesNotBoundIt(string clause)
    {
        var diagnostics = await AnalyzeAsync(IntBody.Replace("CONTRACT", clause, StringComparison.Ordinal), "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "neither a Positive or InRange attribute, a Contract.Requires clause, nor a runtime guard bounds it"
        );
    }

    [TestCase("Contract.Requires(name != null);")]
    [TestCase("Contract.Requires(name is not null);")]
    [TestCase("Contract.Requires(!(name is null));")]
    [TestCase("Contract.Requires(!(name == null));")]
    [TestCase("Contract.Requires(name == null);")]
    public async Task NonNullRequiresClauseIsConsistentWithANonNullClaim(string clause)
    {
        var diagnostics = await AnalyzeNameAsync(NameBody.Replace("CONTRACT", clause, StringComparison.Ordinal));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("Contract.Requires(!(name is null));", true, false)]
    [TestCase("Contract.Requires(!(name == null));", true, false)]
    [TestCase("Contract.Requires(!(name is not null));", false, true)]
    [TestCase("Contract.Requires(!(name != null));", false, true)]
    [TestCase("Contract.Requires(name == null);", false, true)]
    public void NegatedNullRequiresPreservesPolarity(string clause, bool nonNull, bool unknown)
    {
        var validation = ReadParameterValidation(NameBody.Replace("CONTRACT", clause, StringComparison.Ordinal));

        Assert.That(validation, Is.EqualTo(new DeclaredValidation(nonNull, null, null, unknown)));
    }

    [TestCase("Contract.Requires(value >= long.MinValue);")]
    [TestCase("Contract.Requires(value <= long.MaxValue);")]
    [TestCase("Contract.Requires(!(value < long.MinValue));")]
    [TestCase("Contract.Requires(!(value > long.MaxValue));")]
    public void LongBoundaryRequiresStayOpaqueWithoutOverflow(string clause)
    {
        var source = IntBody
            .Replace("int value", "long value", StringComparison.Ordinal)
            .Replace("return value;", "return 0;", StringComparison.Ordinal)
            .Replace("CONTRACT", clause, StringComparison.Ordinal);

        Assert.That(ReadParameterValidation(source), Is.EqualTo(DeclaredValidation.Opaque));
    }

    [Test]
    public void NegatedOverloadedEqualityDoesNotEstablishNonNull()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class CustomRef {
                public static bool operator ==(CustomRef a, CustomRef b) => false;
                public static bool operator !=(CustomRef a, CustomRef b) => true;
            }
            public static class Fixture {
                public static int Get(CustomRef name) {
                    Contract.Requires(!(name == null));
                    return 0;
                }
            }
            """;

        Assert.That(ReadParameterValidation(source), Is.EqualTo(DeclaredValidation.Opaque));
    }

    [TestCase("int", "Contract.Ensures(!(Contract.Result<int>() < 0));", false, 0, null, false)]
    [TestCase("string", "Contract.Ensures(!(Contract.Result<string>() is null));", true, null, null, false)]
    [TestCase("string", "Contract.Ensures(!(Contract.Result<string>() is not null));", false, null, null, true)]
    public void NegatedEnsuresClauseReadsReturnValidationWithCorrectPolarity(
        string returnType,
        string clause,
        bool nonNull,
        long? lower,
        long? upper,
        bool unknown)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public static class Fixture {
                public static {{returnType}} Get() {
                    {{clause}}
                    return default!;
                }
            }
            """;
        var compilation = AnalyzerTestHost.CreateCompilation(source, [MismatchRule]);
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers("Get").Single();
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(method, null, TestContext.CurrentContext.CancellationToken);
        var validation = new DeclaredValidationReader(compilation, method, resolution).ForReturn();

        Assert.That(validation, Is.EqualTo(new DeclaredValidation(nonNull, lower, upper, unknown)));
    }

    private static DeclaredValidation ReadParameterValidation(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, [MismatchRule]);
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers("Get").Single();
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(method, null, TestContext.CurrentContext.CancellationToken);
        return new DeclaredValidationReader(compilation, method, resolution).ForParameter(method.Parameters[0]);
    }

    [Test]
    public async Task NoDeclarationAgainstANonNullClaimIsReported()
    {
        var diagnostics = await AnalyzeNameAsync(NameBody.Replace("CONTRACT", string.Empty, StringComparison.Ordinal));

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "neither a NonNull attribute, a Contract.Requires clause, nor a runtime guard makes it non-null"
        );
    }

    [TestCase("byte")]
    [TestCase("sbyte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    public async Task PositiveAttributeIsConsistentWithAPositiveClaimForEveryIntegralType(string type)
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Fixture {
                /// <param name="value">Any value.</param>
                public static {{type}} Get([Positive] {{type}} value) => value;
            }
            """,
            [MismatchRule],
            "strict",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.Interval("value", "Any value.", 1, null, "Must be positive"))
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task VirtualDocumentedMismatchIsReported()
    {
        var source = """
            using SharpProof.Attributes;
            public class Fixture {
                /// <param name="value">Any value.</param>
                public virtual int Get(int value) {
                    Contract.Requires(value >= 1);
                    return value;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
    }

    [Test]
    public async Task OverrideDocumentedMismatchIsReported()
    {
        var source = """
            using SharpProof.Attributes;
            public class Base {
                public virtual int Get(int value) {
                    Contract.Requires(value >= 1);
                    return value;
                }
            }
            public class Fixture : Base {
                /// <param name="value">Any value.</param>
                public override int Get(int value) {
                    Contract.Requires(value >= 1);
                    return value;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
    }

    [Test]
    public async Task AbstractDocumentedMismatchIsReported()
    {
        var source = """
            using SharpProof.Attributes;
            public abstract class Fixture {
                /// <param name="value">Any value.</param>
                public abstract int Get([Positive] int value);
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
    }

    [Test]
    public async Task InterfaceDefaultDocumentedMismatchIsReported()
    {
        var source = """
            using SharpProof.Attributes;
            public interface Fixture {
                /// <param name="value">Any value.</param>
                int Get(int value) {
                    Contract.Requires(value >= 1);
                    return value;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
    }

    [Test]
    public async Task VirtualMethodWithUnboundedDeclaredFactsStaysSilent()
    {
        var source = """
            using SharpProof.Attributes;
            public class Fixture {
                /// <param name="value">Any value.</param>
                public virtual int Get(int value) {
                    Contract.Requires(value != 3);
                    return value;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "value", "Any value.");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, string subject, string text)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [MismatchRule],
            "strict",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.Interval(subject, text, 0, 1000, text.TrimEnd('.')))
        );
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeNameAsync(string source)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [MismatchRule],
            "strict",
            DocumentedValidationSidecar.File(DocumentedValidationSidecar.NonNull("name", "Any name.", "Any name"))
        );
    }
}
