using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Resources;
using NUnit.Framework;

namespace SharpProof.TestSupport;

internal static class LocalizationAssertions
{
    internal static readonly ImmutableArray<string> VisualStudioLocales =
    [
        "cs",
        "de",
        "es",
        "fr",
        "it",
        "ja",
        "ko",
        "pl",
        "pt-BR",
        "ru",
        "tr",
        "zh-Hans",
        "zh-Hant",
    ];

    internal static void AssertResourceTableLocalized(ResourceManager resourceManager, Type resourceKeysType)
    {
        ArgumentNullException.ThrowIfNull(resourceManager);
        ArgumentNullException.ThrowIfNull(resourceKeysType);

        var neutralAttribute = resourceKeysType.Assembly.GetCustomAttribute<NeutralResourcesLanguageAttribute>();
        Assert.That(neutralAttribute, Is.Not.Null, resourceKeysType.Assembly.GetName().Name);
        Assert.That(neutralAttribute!.CultureName, Is.EqualTo("en"), resourceKeysType.Assembly.GetName().Name);

        var keys = resourceKeysType
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(static field => (string)field.GetRawConstantValue()!)
            .ToImmutableArray();
        Assert.That(keys, Is.Not.Empty, resourceKeysType.FullName);

        var english = CultureInfo.GetCultureInfo("en");
        var fallback = CultureInfo.GetCultureInfo("eo");
        foreach (var key in keys)
        {
            var neutralValue = resourceManager.GetString(key, CultureInfo.InvariantCulture);
            var englishValue = resourceManager.GetString(key, english);
            var fallbackValue = resourceManager.GetString(key, fallback);
            Assert.That(neutralValue, Is.Not.Null.And.Not.Empty, key);
            Assert.That(englishValue, Is.EqualTo(neutralValue), key);
            Assert.That(fallbackValue, Is.EqualTo(neutralValue), key);

            var expectedPlaceholders = ExtractPlaceholderIndices(neutralValue!);
            var sampleArgs = BuildSampleArgs(expectedPlaceholders);

            foreach (var localeName in VisualStudioLocales)
            {
                var culture = CultureInfo.GetCultureInfo(localeName);
                var localized = resourceManager.GetString(key, culture);
                Assert.That(localized, Is.Not.Null.And.Not.Empty, $"{key} [{localeName}]");
                Assert.That(localized, Is.Not.EqualTo(neutralValue), $"{key} [{localeName}] should be translated");

                var actualPlaceholders = ExtractPlaceholderIndices(localized!);
                Assert.That(actualPlaceholders, Is.EquivalentTo(expectedPlaceholders), $"{key} [{localeName}] placeholders");

                if (sampleArgs.Length > 0)
                {
                    var formatted = string.Format(culture, localized!, sampleArgs);
                    Assert.That(formatted, Is.Not.Empty, $"{key} [{localeName}] formatted");
                }
            }
        }
    }

    internal static ImmutableHashSet<int> ExtractPlaceholderIndices(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        var indices = ImmutableHashSet.CreateBuilder<int>();
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] == '{')
            {
                if (i + 1 < format.Length && format[i + 1] == '{')
                {
                    i++;
                    continue;
                }
                var end = format.IndexOf('}', i + 1);
                Assert.That(end, Is.GreaterThan(i + 1), $"Unclosed placeholder in: {format}");
                var inner = format[(i + 1)..end];
                var separator = inner.IndexOfAny([',', ':']);
                var indexText = separator >= 0 ? inner[..separator] : inner;
                Assert.That(
                    int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out var index),
                    Is.True,
                    $"Invalid placeholder '{inner}' in: {format}"
                );
                indices.Add(index);
                i = end;
            }
            else if (format[i] == '}')
            {
                Assert.That(i + 1 < format.Length && format[i + 1] == '}', Is.True, $"Unescaped closing brace in: {format}");
                i++;
            }
        }
        return indices.ToImmutable();
    }

    internal static object[] BuildSampleArgs(ImmutableHashSet<int> placeholders)
    {
        ArgumentNullException.ThrowIfNull(placeholders);
        if (placeholders.IsEmpty)
        {
            return [];
        }
        var count = placeholders.Max() + 1;
        var args = new object[count];
        for (var i = 0; i < count; i++)
        {
            args[i] = "sample_" + i.ToString(CultureInfo.InvariantCulture);
        }
        return args;
    }
}
