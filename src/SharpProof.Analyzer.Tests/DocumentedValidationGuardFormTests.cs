using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// The forms a runtime guard can take. Each guard is read as the set of values it lets
// through. Undocumented guards are reported with that set, so the message shows what the
// reader concluded. A form the reader does not canonicalize must stay silent.
[TestFixture]
public sealed class DocumentedValidationGuardFormTests
{
    private const string UndocumentedRule = "SP0063";

    private const string IntBody = """
        public static class Fixture {
            /// <summary>Gets a value.</summary>
            public static int Get(int value) {
                GUARD
                return value;
            }
        }
        """;

    private const string NameBody = """
        public static class Fixture {
            /// <summary>Gets a name.</summary>
            public static int Get(string name) {
                GUARD
                return 0;
            }
        }
        """;

    [TestCase("if (value < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 1")]
    [TestCase("if (value <= 0) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 1")]
    [TestCase("if (value > 100) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 100")]
    [TestCase("if (value >= 100) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 99")]
    [TestCase("if (0 > value) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 0")]
    [TestCase("if (1 <= value) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 0")]
    [TestCase("if (!(value >= 1)) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 1")]
    [TestCase("if (!(value <= 100)) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 100")]
    [TestCase("if (value != 5) throw new System.ArgumentOutOfRangeException(nameof(value));", "5 through 5")]
    [TestCase("if (!(value == 5)) throw new System.ArgumentOutOfRangeException(nameof(value));", "5 through 5")]
    [TestCase("if (value == 5) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (!(value != 5)) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < 1 && value > 5) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value + 1 < 3) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value is < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (Check(value)) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(value);", "at least 0")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(paramName: nameof(value), value: value);", "at least 0")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(paramName: (value = 1).ToString(), value: value);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThan(paramName: (value = 2).ToString(), other: 1, value: value);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfZero(value);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThan(other: 1, value: value);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);", "at most 100")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThan(value: value, paramName: nameof(value), other: 100);", "at most 100")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(value, 100);", "at most 99")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfEqual(value, 5);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNotEqual(value, 5);", "5 through 5")]
    [TestCase("System.ArgumentNullException.ThrowIfNull(value);", null)]
    [TestCase("if (Limit < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < 1) return 0;", null)]
    [TestCase("throw new System.NotSupportedException();", null)]
    [TestCase("if (value < 1) { System.Console.Write(value); throw new System.ArgumentOutOfRangeException(nameof(value)); }", null)]
    [TestCase("if (value > long.MaxValue) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < long.MinValue) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < 1 | value > 5) throw new System.ArgumentOutOfRangeException(nameof(value));", "1 through 5")]
    [TestCase("if (0 < value) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 0")]
    [TestCase("if (100 >= value) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 101")]
    [TestCase("if (5 == value) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (5 != value) throw new System.ArgumentOutOfRangeException(nameof(value));", "5 through 5")]
    [TestCase("if ((value) < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 1")]
    [TestCase("if (value < Limit) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (!Check(value)) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (!(Check(value))) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(Other());", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(Field);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegative(Prop);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThan(value, Limit);", null)]
    [TestCase(
        "System.Func<int> f = () => { if (value < 1) throw new System.ArgumentOutOfRangeException(nameof(value)); return 1; };",
        null
    )]
    [TestCase("if (Prop < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value % 2 == 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value is < 1 or > 5) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value is 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < 1) { throw new System.ArgumentOutOfRangeException(nameof(value)); }", "at least 1")]
    [TestCase("if (value < 1) throw new System.ArgumentOutOfRangeException(\"x\");", "at least 1")]
    [TestCase("if (value < 1) throw Make();", "at least 1")]
    [TestCase("if (value < 1) { var e = new System.ArgumentOutOfRangeException(nameof(value)); throw e; }", null)]
    [TestCase("if (value < 1) throw new System.ArgumentOutOfRangeException(nameof(value)); else System.Console.Write(1);", null)]
    [TestCase("if (value < 1 || Limit > 3) throw new System.ArgumentOutOfRangeException(nameof(value));", "at least 1")]
    [TestCase("if (value.Equals(3)) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (object.ReferenceEquals(value, 3)) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThan<float>(value, 16777216);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThan<long>(value, 100);", "at most 100")]
    public async Task IntegralGuardAdmitsExactlyTheValuesItLetsThrough(string guard, string? admitted)
    {
        var source = IntBody
            .Replace("GUARD", guard, StringComparison.Ordinal)
            .Replace(
                "public static class Fixture {",
                "public static class Fixture {\n    private static readonly int Limit = 1;\n    private static int Field = 1;\n    private static int Prop { get; set; }\n    private static int Other() => 1;\n    private static System.Exception Make() => new System.ArgumentException();\n    private static bool Check(int v) => v > 0;",
                StringComparison.Ordinal
            );
        var diagnostics = await AnalyzeAsync(source);
        if (admitted is null)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'value' is checked at runtime and admits " + admitted + ", but its XML documentation does not state it"
        );
    }

    [TestCase("if (value > 5UL) throw new System.ArgumentOutOfRangeException(nameof(value));", "at most 5")]
    [TestCase("if (value > 10000000000000000000UL) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    public async Task AnUnsignedGuardIsReadThroughItsConstant(string guard, string? admitted)
    {
        var source = IntBody
            .Replace("int value", "uint value", StringComparison.Ordinal)
            .Replace("return value;", "return 0;", StringComparison.Ordinal)
            .Replace("GUARD", guard, StringComparison.Ordinal);
        var diagnostics = await AnalyzeAsync(source);
        if (admitted is null)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'value' is checked at runtime and admits " + admitted + ", but its XML documentation does not state it"
        );
    }

    [Test]
    public async Task SourceDefinedThrowHelperDoesNotImplyRuntimeValidation()
    {
        var source =
            NameBody.Replace("GUARD", "System.ArgumentNullException.ThrowIfNull(name);", StringComparison.Ordinal)
            + " namespace System { public static class ArgumentNullException { public static void ThrowIfNull(string value) { } } }";

        AnalyzerTestHost.AssertIds(await AnalyzeAsync(source), []);
    }

    [TestCase("if (name is null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name == null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (!(name is not null)) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("System.ArgumentNullException.ThrowIfNull(name);")]
    [TestCase("System.ArgumentException.ThrowIfNullOrEmpty(name);")]
    [TestCase("System.ArgumentException.ThrowIfNullOrWhiteSpace(name);")]
    public async Task NullRejectionAdmitsNonNullValues(string guard)
    {
        var diagnostics = await AnalyzeAsync(NameBody.Replace("GUARD", guard, StringComparison.Ordinal));

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'name' is checked at runtime and admits non-null values, but its XML documentation does not state it"
        );
    }

    [TestCase("if (name is not null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name != null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (!(name is null)) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name is null || name.Length == 0) throw new System.ArgumentException(nameof(name));")]
    public async Task NullRejectionsThatAdmitNothingReadablyAreSilent(string guard)
    {
        var diagnostics = await AnalyzeAsync(NameBody.Replace("GUARD", guard, StringComparison.Ordinal));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("if (name == (string?)null) throw new System.ArgumentNullException(nameof(name));", false)]
    [TestCase("System.ArgumentNullException.ThrowIfNull(Other());", false)]
    [TestCase("System.ArgumentNullException.ThrowIfNull(paramName: name, argument: \"safe\");", false)]
    [TestCase("System.ArgumentNullException.ThrowIfNull(paramName: name = \"safe\", argument: name);", false)]
    [TestCase("System.ArgumentNullException.ThrowIfNull(paramName: name, argument: name);", true)]
    [TestCase("System.ArgumentException.ThrowIfNullOrWhiteSpace(paramName: name, argument: \"safe\");", false)]
    [TestCase("if (Prop is null) throw new System.ArgumentNullException(nameof(name));", false)]
    [TestCase("if (name == \"x\") throw new System.ArgumentNullException(nameof(name));", false)]
    [TestCase("if (default(string) == name) throw new System.ArgumentNullException(nameof(name));", false)]
    [TestCase("if (name is null || Other() is null) throw new System.ArgumentNullException(nameof(name));", true)]
    [TestCase("if ((name) is null) throw new System.ArgumentNullException(nameof(name));", true)]
    public async Task ANullGuardIsReadOnlyWhereItsSubjectIsTheParameter(string guard, bool admitsNonNull)
    {
        var source = """
            #nullable enable
            public static class Fixture {
                private static string? Other() => null;
                private static string? Prop { get; set; }
                /// <summary>Gets a name.</summary>
                public static int Get(string name) {
                    GUARD
                    return 0;
                }
            }
            """.Replace("GUARD", guard, StringComparison.Ordinal);
        var diagnostics = await AnalyzeAsync(source);
        if (!admitsNonNull)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'name' is checked at runtime and admits non-null values, but its XML documentation does not state it"
        );
    }

    [Test]
    public async Task AnOverloadedEqualityOperatorDoesNotEstablishNonNull()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public sealed class Value {
                public static bool operator ==(Value a, Value b) => false;
                public static bool operator !=(Value a, Value b) => true;
            }
            public static class Fixture {
                /// <summary>Gets a value.</summary>
                public static int Get(Value name) {
                    if (name == null) throw new System.ArgumentNullException(nameof(name));
                    return 0;
                }
            }
            """
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnUnrelatedInRangeAttributeCannotSupplyBounds()
    {
        var diagnostics = await AnalyzeAsync(
            """
            namespace SharpProof.Attributes {
                public sealed class InRangeAttribute : System.Attribute {
                    public InRangeAttribute(long[] values, long maximum) { }
                }
            }
            public static class Fixture {
                /// <summary>Gets a value.</summary>
                public static int Get([SharpProof.Attributes.InRange(new long[] { 1 }, 9)] int value) => value;
            }
            """
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task EachParameterOfADisjunctionIsReadSeparately()
    {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Fixture {
                /// <summary>Gets a value.</summary>
                public static int Get(int value, string name) {
                    if (value < 1 || name is null) throw new System.ArgumentException(nameof(value));
                    return value;
                }
            }
            """
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule, UndocumentedRule]);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(source, [UndocumentedRule], "strict");
    }
}
