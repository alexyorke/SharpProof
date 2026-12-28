using System.Globalization;
using NUnit.Framework;
using SharpProof.TestSupport;

namespace SharpProof.Tool.Test;

[TestFixture]
public sealed class ToolLocalizationTests
{
    [Test]
    public void ToolResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(ToolResources.ResourceManager, typeof(ToolResources));
    }

    [Test]
    public void ToolResourceHelpersRejectNullArguments()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentNullException>((Action)(() => ToolResources.GetString(null!)));
            Assert.Throws<ArgumentNullException>((Action)(() => ToolResources.Format(null!, "x")));
            Assert.Throws<ArgumentNullException>((Action)(() => ToolResources.Format(nameof(ToolResources.Error_RequiredOption), null!)));
        }
    }

    [Test]
    public async Task ToolHelpLocalizesUnderNonEnglishUiCulture()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var error = new StringWriter(CultureInfo.InvariantCulture);
            var exitCode = await ToolApplication.RunAsync(
                ["--help"],
                output,
                error,
                static _ => Task.FromResult("10.0.405"),
                TestContext.CurrentContext.CancellationToken
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.Zero);
                Assert.That(output.ToString(), Does.Contain("dotnet sharpproof init"));
                Assert.That(output.ToString(), Does.Not.Contain("SharpProof optional diagnostics tool"));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
