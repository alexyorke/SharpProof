extern alias EditorSuggestionsAssembly;

using System.Globalization;
using NUnit.Framework;
using SharpProof.TestSupport;
using CompanionSuggestionAnalyzer = EditorSuggestionsAssembly::SharpProof.EditorSuggestions.CompanionSuggestionAnalyzer;
using EditorSuggestionResources = EditorSuggestionsAssembly::SharpProof.EditorSuggestions.EditorSuggestionResources;

namespace SharpProof.DeveloperExperience.Tests;

[TestFixture]
public sealed class EditorSuggestionLocalizationTests
{
    [Test]
    public void EditorSuggestionResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(EditorSuggestionResources.ResourceManager, typeof(EditorSuggestionResources));
    }

    [Test]
    public void CompanionSuggestionDescriptorLocalizesAcrossAllVisualStudioLocales()
    {
        var descriptor = new CompanionSuggestionAnalyzer().SupportedDiagnostics.Single();
        var english = CultureInfo.GetCultureInfo("en");
        var enTitle = descriptor.Title.ToString(english);
        var enFormat = descriptor.MessageFormat.ToString(english);
        var enDescription = descriptor.Description.ToString(english);
        var expectedPlaceholders = LocalizationAssertions.ExtractPlaceholderIndices(enFormat);
        var sampleArgs = LocalizationAssertions.BuildSampleArgs(expectedPlaceholders);

        foreach (var localeName in LocalizationAssertions.VisualStudioLocales)
        {
            var culture = CultureInfo.GetCultureInfo(localeName);
            var title = descriptor.Title.ToString(culture);
            var format = descriptor.MessageFormat.ToString(culture);
            var description = descriptor.Description.ToString(culture);

            Assert.That(title, Is.Not.Empty.And.Not.EqualTo(enTitle), $"SPED0001 Title [{localeName}]");
            Assert.That(format, Is.Not.Empty.And.Not.EqualTo(enFormat), $"SPED0001 MessageFormat [{localeName}]");
            Assert.That(description, Is.Not.Empty.And.Not.EqualTo(enDescription), $"SPED0001 Description [{localeName}]");
            Assert.That(
                LocalizationAssertions.ExtractPlaceholderIndices(format),
                Is.EquivalentTo(expectedPlaceholders),
                $"SPED0001 placeholders [{localeName}]"
            );
            Assert.That(string.Format(culture, format, sampleArgs), Is.Not.Empty, $"SPED0001 formatted [{localeName}]");
        }
    }

    [Test]
    public void EditorSuggestionResourceHelperRejectsNullKey()
    {
        Assert.Throws<ArgumentNullException>((Action)(() => EditorSuggestionResources.Localizable(null!)));
    }
}
