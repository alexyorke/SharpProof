using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class UnmodeledStructReadTests
{
    [Test]
    public async Task OnlyAViolationThatHoldsForEveryValueIsReported()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public struct Pair { public int X; public int Y { get; set; } public double D; }

            public static class Sample
            {
                private static void Positive(int x) { Contract.Requires(x > 0); }

                public static void MayHold(Pair p) { Positive(p.X); Positive(p.Y); }

                public static void Guarded(Pair p) { if (p.X > 0) { Positive(p.X); } }

                public static void Never(Pair p) { var x = p.X; Positive(0); }
            }
            """,
            "contracts",
            ["SP0027"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0027"]);
    }
}
