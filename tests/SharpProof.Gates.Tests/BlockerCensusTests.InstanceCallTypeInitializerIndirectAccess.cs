using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string IndirectAccessTypes = """
        public class Holder
        {
            public static readonly int Seed = System.Console.Read();
            public static readonly Holder Shared = new Holder();
            public static Holder Current => Shared;
            public static int SeedValue => Seed;
            public static Holder Create() => new Holder();
            public int Read() => Seed;
            public int ReadWith(int x) => Seed + x;
        }
        """;

    [TestCase("receiver is a static field of the callee type", "public static int M() => Holder.Shared.Read();")]
    [TestCase("receiver is a static property of the callee type", "public static int M() => Holder.Current.Read();")]
    [TestCase("receiver is a static call of the callee type", "public static int M() => Holder.Create().Read();")]
    [TestCase("argument is a static field of the callee type", "public static int M(Holder h) => h.ReadWith(Holder.Seed);")]
    [TestCase("argument is a static property of the callee type", "public static int M(Holder h) => h.ReadWith(Holder.SeedValue);")]
    [TestCase("argument contains a static field of the callee type", "public static int M(Holder h) => h.ReadWith(Holder.Seed + 1);")]
    public void InstanceCallsWithIndirectStaticAccessToCalleeStorageLowerExactly(string name, string member)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile(IndirectAccessTypes + " public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), name + ": " + string.Join(" ; ", labels));
    }
}
