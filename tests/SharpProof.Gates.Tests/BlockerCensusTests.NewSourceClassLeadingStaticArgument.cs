using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string LeadingStaticArgumentTypes = """
        public class Holder
        {
            public static readonly int Seed = System.Console.Read();
            public static int SeedValue => Seed;
            public static int Compute() => Seed;
            private readonly int _v;
            public Holder(int v) { _v = v + Seed; }
            public int Read() => _v;
        }
        """;

    [TestCase("constructor argument is a static field of the constructed type", "public static int M() => new Holder(Holder.Seed).Read();")]
    [TestCase("constructor argument is a static property of the constructed type", "public static int M() => new Holder(Holder.SeedValue).Read();")]
    [TestCase("constructor argument is a static call of the constructed type", "public static int M() => new Holder(Holder.Compute()).Read();")]
    [TestCase("constructor argument contains a static field of the constructed type", "public static int M() => new Holder(Holder.Seed + 1).Read();")]
    [TestCase("allocation statement argument is a static field of the constructed type", "public static int M() { var h = new Holder(Holder.Seed); return h.Read(); }")]
    public void AllocationsWithLeadingStaticArgumentAccessToCalleeStorageLowerExactly(string name, string member)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile(LeadingStaticArgumentTypes + " public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), name + ": " + string.Join(" ; ", labels));
    }
}
