using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AutoPropertyEffectRegressionTests
{
    [Test]
    public async Task AutoPropertyReadsRemainProvableForEffectContracts()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            #nullable enable
            using SharpProof.Attributes;

            public sealed class Dto
            {
                public int Age { get; set; }
                public static int Count { get; set; }
            }

            public static class Sample
            {
                [EnforcePure]
                public static int Read(Dto value) => value.Age;

                [DoesNotThrow]
                public static int NoThrow() => Dto.Count;

                [ZeroAllocations]
                public static int NoAllocation() => Dto.Count;
            }
            """,
            "effects",
            []
        );

        Assert.That(diagnostics, Is.Empty);
    }

    // A C# 14 `field` getter with a body runs that body.
    [Test]
    public async Task AFieldGetterWithABodyKeepsItsEffects()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public sealed class Dto
            {
                private static int s_reads;
                public int Age { get { s_reads++; return field; } set; }
                public string Name => field ??= string.Concat(System.Linq.Enumerable.Select(new[] { 1 }, item => (s_reads++).ToString()));
            }

            public static class Sample
            {
                [EnforcePure]
                public static int Read(Dto value) => value.Age;

                [EnforcePure]
                public static string Unexpanded(Dto value) => value.Name;
            }
            """,
            "effects",
            []
        );

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(["SP0002", "SP0002"]));
    }
}
