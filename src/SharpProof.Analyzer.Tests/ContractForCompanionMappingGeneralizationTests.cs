using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class ContractForCompanionMappingGeneralizationTests
{
    private static readonly ImmutableArray<string> DiagnosticIds =
        ["SPCF0001", "SPCF0003", "SPCF0004", "SPCF0005", "SPCF0006", "SPCF0007", "SPCF0008"];

    [Test]
    public async Task PrivateHelperCompanionIsAcceptedAndMatchedBodyStillValidated()
    {
        var clean = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Target { public static int Map(int value) => value; }
            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                public static int Map(int value)
                {
                    Contract.Ensures(Contract.Result<int>() >= value);
                    return NonNegative(value) ? value : 0;
                }
                private static bool NonNegative(int v) => v >= 0;
            }
            """);
        var misplaced = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Target { public static int Map(int value) => value; }
            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                public static int Map(int value)
                {
                    var copy = value;
                    Contract.Ensures(Contract.Result<int>() == copy);
                    return copy;
                }
                private static bool NonNegative(int v) => v >= 0;
            }
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clean, Is.Empty);
            AnalyzerTestHost.AssertIds(misplaced, ["SPCF0008"]);
        }
    }

    [Test]
    public async Task PublicExtraIsDiagnosedEvenWhenTheSurfaceIsIncomplete()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Target
            {
                public static int Map(int value) => value;
                public static int Other(int value) => value;
            }
            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                public static int Map(int value) => value;
                public static int Extra(int value) => value;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SPCF0004", "SPCF0005"]);
    }

    [Test]
    public async Task WrongSignatureSameNameReportsMissingMemberAndSignatureMismatch()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Target { public static int Map(int value) => value; }
            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                public static int Map(string value) => value.Length;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SPCF0004", "SPCF0005"]);
    }

    [Test]
    public async Task PrivateWrongSignatureSameNameIsNotAccepted()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Target { public static int Map(int value) => value; }
            [ContractFor(typeof(Target))]
            public static class TargetContracts
            {
                private static int Map(string value) => value.Length;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SPCF0004"]);
    }

    private static Task<System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.Diagnostic>> AnalyzeAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return AnalyzerTestHost.AnalyzeAsync(source, "CONTRACTS", DiagnosticIds);
    }
}
