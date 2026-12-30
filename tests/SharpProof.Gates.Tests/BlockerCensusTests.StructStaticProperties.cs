using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("System.Console.WriteLine(); return Cache.Value;")]
    [TestCase("int n = data[0]; return n + Cache.Seed;")]
    [TestCase("return data[0] + Cache.Value + Cache.Seed;")]
    public void AStaticStructPropertyCanInitializeAroundEarlierObservations(string body)
    {
        var (compilation, declaration) = Compile(
            $$"""
            public struct Cache
            {
                private static int seed = System.Environment.TickCount;
                public static int Seed => seed;
                public static int Value { get; } = System.Environment.ProcessorCount;
            }
            public class C { public static int M(int[] data) { {{body}} } }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
