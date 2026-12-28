using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerCollector;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DiagnosticHelpLinkTests
{
    private const string ExpectedHelpLinkPrefix = "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#";

    [Test]
    public void DiagnosticHelpLinksUseTheDiagnosticId()
    {
        var analyzerDescriptors = new SharpProofAnalyzer().SupportedDiagnostics;
        var collectorDescriptors = new FinalCompilationCollectorAnalyzer().SupportedDiagnostics;

        Assert.That(
            analyzerDescriptors.Select(static descriptor => descriptor.Id).Distinct(StringComparer.Ordinal).Count(),
            Is.EqualTo(analyzerDescriptors.Length),
            "SharpProofAnalyzer must not declare duplicate diagnostic IDs."
        );

        var allDescriptors = analyzerDescriptors.AddRange(collectorDescriptors);

        Assert.That(allDescriptors, Is.Not.Empty);

        using (Assert.EnterMultipleScope())
        {
            foreach (var descriptor in allDescriptors)
            {
                Assert.That(descriptor.Id, Is.Not.Null.And.Not.Empty);
                Assert.That(descriptor.HelpLinkUri, Is.Not.Null.And.Not.Empty, $"Descriptor {descriptor.Id} must define HelpLinkUri.");
                Assert.That(
                    descriptor.HelpLinkUri,
                    Does.StartWith(ExpectedHelpLinkPrefix),
                    $"Descriptor {descriptor.Id} HelpLinkUri must point to docs/diagnostic-examples.md."
                );

                var anchor = descriptor.HelpLinkUri[ExpectedHelpLinkPrefix.Length..];
                Assert.That(
                    anchor,
                    Is.EqualTo(descriptor.Id.ToLowerInvariant()),
                    $"Descriptor {descriptor.Id} HelpLinkUri anchor should match lowercase diagnostic ID."
                );
            }
        }
    }
}
