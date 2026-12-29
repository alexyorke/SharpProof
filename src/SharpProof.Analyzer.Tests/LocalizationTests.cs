using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.TestSupport;

namespace SharpProof.Analyzer.Test;

[TestFixture]
[NonParallelizable]
public sealed class LocalizationTests
{
    [Test]
    public void AnalyzerResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(AnalyzerResources.ResourceManager, typeof(AnalyzerResources));
    }

    [Test]
    public void CompilerCollectorResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(CompilerCollectorResources.ResourceManager, typeof(CompilerCollectorResources));
    }

    [Test]
    public void AllSupportedAnalyzerDescriptorsLocalizeAcrossAllVisualStudioLocales()
    {
        AssertDescriptorsLocalized(new SharpProofAnalyzer().SupportedDiagnostics);
        AssertDescriptorsLocalized(new FinalCompilationCollectorAnalyzer().SupportedDiagnostics);
    }

    [Test]
    public void AnalyzerDiagnosticCatalogLocalizesUnderNonEnglishUiCulture()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja");
            var (_, nestedReason) = AnalyzerDiagnosticCatalog.DescribeIntrinsicViolation(
                ContractBindingFailure.NestedOld,
                ContractIntrinsic.Result
            );
            var placementReason = AnalyzerDiagnosticCatalog.DescribePlacement(ContractClausePlacement.Late);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nestedReason, Does.Contain("Contract.Result").And.Contain("Contract.Old"));
                Assert.That(nestedReason, Is.Not.EqualTo("Contract.Result cannot be nested inside Contract.Old"));
                Assert.That(placementReason, Is.Not.Empty.And.Not.EqualTo("expected the clause before every non-contract statement"));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void ResourceHelpersRejectNullKeys()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentNullException>((Action)(() => AnalyzerResources.Localizable(null!)));
            Assert.Throws<ArgumentNullException>((Action)(() => AnalyzerResources.GetString(null!)));
            Assert.Throws<ArgumentNullException>((Action)(() => AnalyzerResources.Format(null!, "x")));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => AnalyzerResources.Format(nameof(AnalyzerResources.Intrinsic_NestedOld), null!))
            );
            Assert.Throws<ArgumentNullException>((Action)(() => CompilerCollectorResources.Localizable(null!)));
        }
    }

    private static void AssertDescriptorsLocalized(ImmutableArray<DiagnosticDescriptor> descriptors)
    {
        Assert.That(descriptors, Is.Not.Empty);
        var english = CultureInfo.GetCultureInfo("en");
        foreach (var descriptor in descriptors)
        {
            var enTitle = descriptor.Title.ToString(english);
            var enFormat = descriptor.MessageFormat.ToString(english);
            var enDescription = descriptor.Description.ToString(english);
            Assert.That(enTitle, Is.Not.Empty, descriptor.Id);
            Assert.That(enFormat, Is.Not.Empty, descriptor.Id);
            Assert.That(enDescription, Is.Not.Empty, descriptor.Id);

            var expectedPlaceholders = LocalizationAssertions.ExtractPlaceholderIndices(enFormat);
            var sampleArgs = LocalizationAssertions.BuildSampleArgs(expectedPlaceholders);

            foreach (var localeName in LocalizationAssertions.VisualStudioLocales)
            {
                var culture = CultureInfo.GetCultureInfo(localeName);
                var title = descriptor.Title.ToString(culture);
                var format = descriptor.MessageFormat.ToString(culture);
                var description = descriptor.Description.ToString(culture);

                Assert.That(title, Is.Not.Empty.And.Not.EqualTo(enTitle), $"{descriptor.Id} Title [{localeName}]");
                Assert.That(description, Is.Not.Empty.And.Not.EqualTo(enDescription), $"{descriptor.Id} Description [{localeName}]");
                if (enFormat != "{0}")
                {
                    Assert.That(format, Is.Not.Empty.And.Not.EqualTo(enFormat), $"{descriptor.Id} MessageFormat [{localeName}]");
                    Assert.That(
                        LocalizationAssertions.ExtractPlaceholderIndices(format),
                        Is.EquivalentTo(expectedPlaceholders),
                        $"{descriptor.Id} MessageFormat placeholders [{localeName}]"
                    );
                }
                if (sampleArgs.Length > 0)
                {
                    Assert.That(string.Format(culture, format, sampleArgs), Is.Not.Empty, $"{descriptor.Id} format [{localeName}]");
                }
            }
        }
    }
}
