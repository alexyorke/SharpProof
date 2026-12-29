using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Testing;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AnalyzerConfigurationPackageDefaultTests
{
    [Test]
    public void AnalyzerConfigurationOverridesOnlyDefaultedFeatures()
    {
        var configuration = CompilerConfiguration.FromOptions(
            new DictionaryAnalyzerConfigOptionsProvider(
                new DictionaryAnalyzerConfigOptions([
                    ("build_property.SharpProofProfile", "strict"),
                    ("build_property._SharpProofProfileWasDefaulted", "false"),
                    ("build_property.SharpProofFeatures", "all"),
                    ("build_property._SharpProofFeaturesWasDefaulted", "true"),
                    ("build_property.SharpProofVerify", "true"),
                    ("sharpproof_profile", "strict"),
                    ("sharpproof_features", "contracts"),
                ])
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.Profile, Is.EqualTo(SharpProofProfile.Strict));
            Assert.That(configuration.Features, Is.EqualTo(SharpProofFeatures.Contracts));
            Assert.That(configuration.InvalidConfigurationValues, Is.Empty);
        }
    }

    [Test]
    public void ExplicitFeatureDoesNotMakeDefaultProfileLookExplicit()
    {
        var configuration = CompilerConfiguration.FromOptions(
            new DictionaryAnalyzerConfigOptionsProvider(
                new DictionaryAnalyzerConfigOptions([
                    ("build_property.SharpProofProfile", "advisory"),
                    ("build_property._SharpProofProfileWasDefaulted", "true"),
                    ("build_property.SharpProofFeatures", "effects"),
                    ("build_property._SharpProofFeaturesWasDefaulted", "false"),
                    ("build_property.SharpProofVerify", "false"),
                    ("sharpproof_profile", "strict"),
                ])
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.Profile, Is.EqualTo(SharpProofProfile.Off));
            Assert.That(configuration.InvalidConfigurationValues, Has.Length.EqualTo(1));
            Assert.That(configuration.InvalidConfigurationValues[0].Reason, Does.Contain("must match the MSBuild SharpProofProfile"));
        }
    }

    [Test]
    public void TreeAnalyzerConfigurationCannotOverridePackageProfileDefault()
    {
        var global = new DictionaryAnalyzerConfigOptions([
            ("build_property.SharpProofProfile", "advisory"),
            ("build_property.SharpProofFeatures", "all"),
        ]);
        var tree = new DictionaryAnalyzerConfigOptions([("sharpproof_profile", "strict")]);

        var invalid = CompilerConfiguration.GetInvalidTreeConfigurationValues(tree, global);

        Assert.That(invalid, Has.Length.EqualTo(1));
    }

    [Test]
    public void ExplicitMsBuildProfileStillConflictsWithAnalyzerConfiguration()
    {
        var configuration = CompilerConfiguration.FromOptions(
            new DictionaryAnalyzerConfigOptionsProvider(
                new DictionaryAnalyzerConfigOptions([
                    ("build_property.SharpProofProfile", "off"),
                    ("build_property._SharpProofProfileWasDefaulted", "false"),
                    ("build_property.SharpProofFeatures", "all"),
                    ("build_property._SharpProofFeaturesWasDefaulted", "true"),
                    ("sharpproof_profile", "strict"),
                ])
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.Profile, Is.EqualTo(SharpProofProfile.Off));
            Assert.That(configuration.InvalidConfigurationValues, Has.Length.EqualTo(1));
            Assert.That(configuration.InvalidConfigurationValues[0].Reason, Does.Contain("aliases disagree"));
        }
    }
}
