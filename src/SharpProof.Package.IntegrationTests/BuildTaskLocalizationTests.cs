using NUnit.Framework;
using SharpProof.BuildTasks;
using SharpProof.TestSupport;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class BuildTaskLocalizationTests
{
    [Test]
    public void BuildTaskResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(
            BuildTaskResources.ResourceManager,
            typeof(BuildTaskResources));
    }

    [Test]
    public void BuildTaskResourceHelperRejectsNullKey()
    {
        Assert.Throws<ArgumentNullException>((Action)(() => BuildTaskResources.GetString(null!)));
    }
}
