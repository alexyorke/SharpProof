using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class ContractForCompanionAttributeAnalyzerTests
{
    private static readonly ImmutableArray<string> DiagnosticIds = ["SPCF0011"];

    [TestCase("[EffectContract(SharpProofEffect.None)]", "EffectContractAttribute", TestName = "EffectContractIsRejected")]
    [TestCase(
        "[ResourceUpperBound(ResourceMetric.LoopBodyEntries, 1)]",
        "ResourceUpperBoundAttribute",
        TestName = "ResourceUpperBoundIsRejected"
    )]
    public async Task UnsupportedAttributeOnACompanionMemberIsReported(string attribute, string name)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(name);

        var diagnostics = await AnalyzeAsync(Companion(attribute));

        Assert.That(
            diagnostics.Select(static diagnostic =>
                diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            ),
            Is.EqualTo(
                new[] { "SPCF0011 Companion method 'Map' declares " + name + ", which a ContractFor member cannot declare for its target" }
            )
        );
    }

    [TestCase("[EnforcePure]")]
    [TestCase("[DoesNotThrow]")]
    [TestCase("[ZeroAllocations]")]
    public async Task EffectAttributesOnACompanionMemberAreAccepted(string attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        Assert.That(await AnalyzeAsync(Companion(attribute)), Is.Empty);
    }

    [TestCase("[EffectContract(SharpProofEffect.None)]", "Value", "EffectContractAttribute", TestName = "EffectContractOnPropertyIsRejected")]
    public async Task UnsupportedAttributeOnACompanionPropertyIsReported(string attribute, string memberName, string name)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(memberName);
        ArgumentNullException.ThrowIfNull(name);

        var diagnostics = await AnalyzeAsync(PropertyCompanion(attribute));

        Assert.That(
            diagnostics.Select(static diagnostic =>
                diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            ),
            Is.EqualTo(
                new[] { "SPCF0011 Companion method '" + memberName + "' declares " + name + ", which a ContractFor member cannot declare for its target" }
            )
        );
        Assert.That(diagnostics[0].Location.GetLineSpan().StartLinePosition.Line, Is.EqualTo(9));
    }

    [TestCase("[EffectContract(SharpProofEffect.None)]", "EffectContractAttribute", TestName = "EffectContractOnPropertyGetterIsRejected")]
    [TestCase(
        "[ResourceUpperBound(ResourceMetric.LoopBodyEntries, 1)]",
        "ResourceUpperBoundAttribute",
        TestName = "ResourceUpperBoundOnPropertyGetterIsRejected"
    )]
    public async Task UnsupportedAttributeOnACompanionPropertyGetterIsReported(string attribute, string name)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(name);

        var source = """
                using SharpProof.Attributes;

                public static class Target
                {
                    public static int Value => 0;
                }

                [ContractFor(typeof(Target))]
                public static class TargetContracts
                {
                    public static int Value
                    {
                """
            + attribute
            + """

                        get => 0;
                    }
                }
                """;

        var diagnostics = await AnalyzeAsync(source);

        Assert.That(
            diagnostics.Select(static diagnostic =>
                diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            ),
            Is.EqualTo(
                new[] { "SPCF0011 Companion method 'get_Value' declares " + name + ", which a ContractFor member cannot declare for its target" }
            )
        );
    }

    [TestCase("[EnforcePure]")]
    [TestCase("[DoesNotThrow]")]
    [TestCase("[ZeroAllocations]")]
    public async Task EffectAttributesOnACompanionPropertyAreAccepted(string attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        Assert.That(await AnalyzeAsync(PropertyCompanion(attribute)), Is.Empty);
    }

    [Test]
    public async Task EffectContractOnTargetPropertyIsAccepted()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class Target
            {
                [EffectContract(SharpProofEffect.None)]
                public static int Value => 0;
            }

            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                public static int Value => 0;
            }
            """;

        Assert.That(await AnalyzeAsync(source), Is.Empty);
    }

    [Test]
    public async Task EffectContractOnReadWriteCompanionPropertyIsReportedOnce()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class Target
            {
                public static int Value { get => 0; set { } }
            }

            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                [EffectContract(SharpProofEffect.None)]
                public static int Value { get => 0; set { } }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        Assert.That(
            diagnostics.Select(static diagnostic =>
                diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            ),
            Is.EqualTo(
                new[] { "SPCF0011 Companion method 'Value' declares EffectContractAttribute, which a ContractFor member cannot declare for its target" }
            )
        );
    }

    private static string Companion(string attribute)
    {
        return """
                using SharpProof.Attributes;

                public static class Target
                {
                    public static int Map(int value) => value;
                }

                [ContractFor(typeof(Target))]
                public static class TargetContracts
                {
                """
            + attribute
            + """

                    public static int Map(int value) => value;
                }
                """;
    }

    private static string PropertyCompanion(string attribute)
    {
        return """
                using SharpProof.Attributes;

                public static class Target
                {
                    public static int Value => 0;
                }

                [ContractFor(typeof(Target))]
                public static class TargetContracts
                {
                """
            + attribute
            + """

                    public static int Value => 0;
                }
                """;
    }

    private static Task<ImmutableArray<Microsoft.CodeAnalysis.Diagnostic>> AnalyzeAsync(string source)
    {
        return AnalyzerTestHost.AnalyzeAsync(source, mode: "CONTRACTS", enabledIds: DiagnosticIds);
    }
}
