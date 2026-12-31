using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class ComplexityReportTests
{
    private const string Source = """
        public static class Fixture
        {
            public static int Hot(int n)
            {
                var total = 0;
                for (var i = 0; i < n; i++)
                    for (var j = 0; j < n; j++)
                        total += i * j;
                return total;
            }

            public static int Cold(int x)
            {
                return x + 1;
            }
        }
        """;

    [Test]
    public async Task EnabledReportContainsPerLineRollupsAndBudget()
    {
        var reportPath = Path.Combine(Path.GetTempPath(), "sharpproof-complexity-" + Guid.NewGuid().ToString("N") + ".html");
        try
        {
            var compilation = AnalyzerTestHost.CreateCompilation(Source, [], filePath: "Fixture.cs");
            var values = ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
                .Add(ComplexityReport.PathOption, reportPath);
            var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
                compilation, values, cancellationToken: TestContext.CurrentContext.CancellationToken);
            Assert.That(File.Exists(reportPath), Is.True, "opt-in report must be written at compilation end");
            var html = await File.ReadAllTextAsync(reportPath, TestContext.CurrentContext.CancellationToken);
            Assert.That(html, Does.Contain("Fixture.cs"));
            Assert.That(html, Does.Contain("total += i * j;"));
            Assert.That(html, Does.Contain("32768"));

            var methodTotals = Regex.Matches(html, "— (\\d+) / 32768")
                .Select(static match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToArray();
            Assert.That(methodTotals.Length, Is.EqualTo(2));
            Assert.That(methodTotals[0], Is.GreaterThan(methodTotals[1]), "nested-loop method must spend more than the one-line method");
            Assert.That(methodTotals[1], Is.GreaterThan(0));

            var headerTotal = long.Parse(
                Regex.Match(html, "Total lowering work: <strong>(\\d+)</strong>").Groups[1].Value,
                CultureInfo.InvariantCulture);
            var lineSum = Regex.Matches(html, "<td class=\"num\">\\d+</td><td class=\"num\">(\\d+)</td>")
                .Sum(static match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.That(lineSum, Is.EqualTo(headerTotal), "per-line spend must roll up exactly to the reported total");
            Assert.That(diagnostics.Any(static d => d.Id.StartsWith("AD", StringComparison.Ordinal)), Is.False);
        }
        finally
        {
            if (File.Exists(reportPath))
            { File.Delete(reportPath); }
        }
    }

    [Test]
    public async Task DisabledReportWritesNothingAndKeepsDiagnosticsIdentical()
    {
        var reportPath = Path.Combine(Path.GetTempPath(), "sharpproof-complexity-off-" + Guid.NewGuid().ToString("N") + ".html");
        try
        {
            var compilation = AnalyzerTestHost.CreateCompilation(Source, [], filePath: "Fixture.cs");
            var enabled = await AnalyzerTestHost.AnalyzeAsync(
                compilation,
                ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
                    .Add(ComplexityReport.PathOption, reportPath),
                cancellationToken: TestContext.CurrentContext.CancellationToken);
            Assert.That(File.Exists(reportPath), Is.True);
            File.Delete(reportPath);
            var disabled = await AnalyzerTestHost.AnalyzeAsync(
                compilation,
                ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase),
                cancellationToken: TestContext.CurrentContext.CancellationToken);
            Assert.That(File.Exists(reportPath), Is.False, "without the opt-in property no report may be written");
            Assert.That(
                disabled.Select(static d => d.Id).ToArray(),
                Is.EqualTo(enabled.Select(static d => d.Id).ToArray()),
                "enabling the report must not change diagnostics");
        }
        finally
        {
            if (File.Exists(reportPath))
            { File.Delete(reportPath); }
        }
    }
}
