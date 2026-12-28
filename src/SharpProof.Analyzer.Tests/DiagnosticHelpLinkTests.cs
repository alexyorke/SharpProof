using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerCollector;

namespace SharpProof.Analyzer.Test;

[TestFixture]
[SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "GitHub Markdown heading anchors are defined in lowercase.")]
public sealed class DiagnosticHelpLinkTests
{
    private const string ExpectedHelpLinkPrefix =
        "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#";

    [Test]
    public void EveryDiagnosticDescriptorHelpLinkAnchorExistsInDiagnosticExamplesDocumentation()
    {
        var docsPath = Path.Combine(TestRepository.FindRoot(), "docs", "diagnostic-examples.md");
        Assert.That(File.Exists(docsPath), Is.True, $"Missing documentation file: {docsPath}");
        var anchors = ExtractGitHubAnchors(File.ReadAllText(docsPath));

        var analyzerDescriptors = new SharpProofAnalyzer().SupportedDiagnostics;
        var collectorDescriptors = new FinalCompilationCollectorAnalyzer().SupportedDiagnostics;

        Assert.That(
            analyzerDescriptors.Select(static descriptor => descriptor.Id).Distinct(StringComparer.Ordinal).Count(),
            Is.EqualTo(analyzerDescriptors.Length),
            "SharpProofAnalyzer must not declare duplicate diagnostic IDs.");

        var allDescriptors = analyzerDescriptors.AddRange(collectorDescriptors);
        Assert.That(allDescriptors, Is.Not.Empty);

        using (Assert.EnterMultipleScope())
        {
            foreach (var descriptor in allDescriptors)
            {
                Assert.That(descriptor.Id, Is.Not.Null.And.Not.Empty);
                Assert.That(descriptor.HelpLinkUri, Is.Not.Null.And.Not.Empty,
                    $"Descriptor {descriptor.Id} must define HelpLinkUri.");
                Assert.That(descriptor.HelpLinkUri, Does.StartWith(ExpectedHelpLinkPrefix),
                    $"Descriptor {descriptor.Id} HelpLinkUri must point to docs/diagnostic-examples.md.");

                var anchor = descriptor.HelpLinkUri[ExpectedHelpLinkPrefix.Length..];
                Assert.That(anchor, Is.EqualTo(descriptor.Id.ToLowerInvariant()),
                    $"Descriptor {descriptor.Id} HelpLinkUri anchor should match lowercase diagnostic ID.");
                Assert.That(anchors.Contains(anchor), Is.True,
                    $"Descriptor {descriptor.Id} references missing anchor '#{anchor}' in docs/diagnostic-examples.md.");
            }
        }
    }

    private static ImmutableHashSet<string> ExtractGitHubAnchors(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var withoutCodeFences = Regex.Replace(
            markdown,
            @"(?ms)^\s*(```|~~~).*?^\s*\1[^\r\n]*$",
            string.Empty,
            RegexOptions.None,
            TimeSpan.FromSeconds(5));

        var anchors = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in Regex.Matches(
            withoutCodeFences,
            @"(?m)^ {0,3}#{1,6}\s+(.+?)\s*#*\s*$",
            RegexOptions.None,
            TimeSpan.FromSeconds(5)))
        {
            var heading = match.Groups[1].Value.ToLowerInvariant();
            var withoutMarkup = Regex.Replace(heading, "<[^>]+>", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5));
            var slug = Regex.Replace(
                Regex.Replace(withoutMarkup, @"[^\p{L}\p{N}_\-\s]", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5)),
                @"\s",
                "-",
                RegexOptions.None,
                TimeSpan.FromSeconds(5));
            if (counts.TryGetValue(slug, out var seen))
            {
                counts[slug] = seen + 1;
                anchors.Add(slug + "-" + (seen + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                counts[slug] = 0;
                anchors.Add(slug);
            }
        }

        return anchors.ToImmutable();
    }
}
