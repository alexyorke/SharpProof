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
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfZero(value);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);", "at least 1")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);", "at most 100")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(value, 100);", "at most 99")]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfEqual(value, 5);", null)]
    [TestCase("System.ArgumentOutOfRangeException.ThrowIfNotEqual(value, 5);", "5 through 5")]
    [TestCase("System.ArgumentNullException.ThrowIfNull(value);", null)]
    [TestCase("if (Limit < 1) throw new System.ArgumentOutOfRangeException(nameof(value));", null)]
    [TestCase("if (value < 1) return 0;", null)]
    [TestCase("throw new System.NotSupportedException();", null)]
    [TestCase("if (value < 1) { System.Console.Write(value); throw new System.ArgumentOutOfRangeException(nameof(value)); }", null)]
    public async Task IntegralGuardAdmitsExactlyTheValuesItLetsThrough(string guard, string? admitted)
    {
        var source = IntBody.Replace("GUARD", guard, StringComparison.Ordinal).Replace(
            "public static class Fixture {",
            "public static class Fixture {\n    private static readonly int Limit = 1;\n    private static bool Check(int v) => v > 0;",
            StringComparison.Ordinal);
        var diagnostics = await Analyze(source);
        if (admitted is null)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0],
            "Parameter 'value' is checked at runtime and admits " + admitted + ", but its XML documentation does not state it");
    }

    [TestCase("if (name is null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name == null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (!(name is not null)) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("System.ArgumentNullException.ThrowIfNull(name);")]
    [TestCase("System.ArgumentException.ThrowIfNullOrEmpty(name);")]
    public async Task NullRejectionAdmitsNonNullValues(string guard)
    {
        var diagnostics = await Analyze(NameBody.Replace("GUARD", guard, StringComparison.Ordinal));
        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0],
            "Parameter 'name' is checked at runtime and admits non-null values, but its XML documentation does not state it");
    }

    [TestCase("if (name is not null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name != null) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (!(name is null)) throw new System.ArgumentNullException(nameof(name));")]
    [TestCase("if (name is null || name.Length == 0) throw new System.ArgumentException(nameof(name));")]
    public async Task NullRejectionsThatAdmitNothingReadablyAreSilent(string guard)
    {
        var diagnostics = await Analyze(NameBody.Replace("GUARD", guard, StringComparison.Ordinal));
        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task EachParameterOfADisjunctionIsReadSeparately()
    {
        var diagnostics = await Analyze("""
            public static class Fixture {
                /// <summary>Gets a value.</summary>
                public static int Get(int value, string name) {
                    if (value < 1 || name is null) throw new System.ArgumentException(nameof(value));
                    return value;
                }
            }
            """);
        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule, UndocumentedRule]);
    }

    private static Task<ImmutableArray<Diagnostic>> Analyze(string source)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(source, [UndocumentedRule], "strict");
    }
}
