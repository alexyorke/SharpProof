using System.Globalization;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class EquivalenceAnalyzerTests
{
    [Test]
    public async Task MatchingEquivalenceGroupProducesNoUsageDiagnostics()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Refactoring {
                [EquivalentTo("double-int")]
                public static int DoubleA(int x) => unchecked(x + x);

                [EquivalentTo("double-int")]
                public static int DoubleB(int x) => unchecked(x * 2);
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);

        Assert.That(diagnostics.Where(static d => d.Id == "SP0024"), Is.Empty);
    }

    [TestCase("\"\"")]
    [TestCase("\"   \"")]
    [TestCase("null!")]
    public async Task EmptyOrWhitespaceEquivalenceIdReportsSP0024(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var source = $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo({{argument}})]
                public static int Target(int x) => x;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("EquivalentTo"));
    }

    [Test]
    public async Task ParameterCountMismatchReportsSP0024()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("sig-count")]
                public static int First(int x) => x;

                [EquivalentTo("sig-count")]
                public static int Second(int x, int y) => x + y;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("parameter count"));
    }

    [Test]
    public async Task ParameterTypeMismatchReportsSP0024()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("sig-param-type")]
                public static int First(int x) => x;

                [EquivalentTo("sig-param-type")]
                public static int Second(long x) => (int)x;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("parameter 0 type"));
    }

    [Test]
    public async Task ReturnTypeMismatchReportsSP0024()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("sig-return")]
                public static int First(int x) => x;

                [EquivalentTo("sig-return")]
                public static long Second(int x) => x;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("return type"));
    }

    [Test]
    public async Task StaticVsInstanceMismatchReportsSP0024()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class Subject {
                [EquivalentTo("sig-static")]
                public static int First(int x) => x;

                [EquivalentTo("sig-static")]
                public int Second(int x) => x;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("static"));
    }

    [Test]
    public async Task MultipleGroupsWithAllowMultipleReportsOnlyMismatchedGroup()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("valid-group")]
                [EquivalentTo("broken-group")]
                public static int Anchor(int x) => x;

                [EquivalentTo("valid-group")]
                public static int Matching(int x) => x + 0;

                [EquivalentTo("broken-group")]
                public static long Mismatched(int x) => x;
            }
            """;

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, mode: null, enabledIds: ["SP0024"]);
        var sp0024 = diagnostics.Where(static d => d.Id == "SP0024").ToArray();

        Assert.That(sp0024, Has.Length.EqualTo(1));
        Assert.That(sp0024[0].GetMessage(CultureInfo.InvariantCulture), Does.Contain("broken-group"));
    }
}
