using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string StaticPropertyAfterHeapTypes = """
        public sealed class Box { public int Value; public string Label = ""; public int Touch() => Value; }
        public static class Eager
        {
            public static int Hits { get; set; } = Touch();
            private static int Touch() { System.Console.WriteLine(); return 5; }
        }
        public static class EagerGetOnly
        {
            public static int Hits { get; } = Touch();
            private static int Touch() { System.Console.WriteLine(); return 5; }
        }
        public static class EagerString
        {
            public static string Name { get; } = Touch();
            private static string Touch() { System.Console.WriteLine(); return "x"; }
        }
        public static class Computed
        {
            private static int _seed = Touch();
            public static int Hits => _seed + 1;
            private static int Touch() { System.Console.WriteLine(); return 5; }
        }
        public static class ComputedBlock
        {
            private static int _seed = Touch();
            public static int Hits { get { return _seed + 1; } }
            private static int Touch() { System.Console.WriteLine(); return 5; }
        }
        """;

    [TestCase("public static int M(Box b) { var v = b.Value; return Eager.Hits + v; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; var w = Eager.Hits; return w + v; }")]
    [TestCase("public static int M(int[] a) { var v = a[0]; return Eager.Hits + v; }")]
    [TestCase("public static int M(string s) { var n = s.Length; return Eager.Hits + n; }")]
    [TestCase("public static int M(Box b) { var v = b.Label; return Eager.Hits + v.Length; }")]
    [TestCase("public static int M(Box b) => b.Value + Eager.Hits;")]
    [TestCase("public static int M(Box b, int[] a) { var v = b.Value; var u = a[0]; return Eager.Hits + v + u; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; return EagerGetOnly.Hits + v; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; return EagerString.Name.Length + v; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; return ComputedBlock.Hits + v; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; return Computed.Hits + v; }")]
    [TestCase("public static int M(System.Collections.Generic.List<int> l) { var v = l[0]; return Eager.Hits + v; }")]
    [TestCase("public static int M(Box b) { b.Touch(); return Eager.Hits; }")]
    [TestCase("public static int M(Box b) { var v = b.Value; return v + Eager.Hits; }")]
    public void StaticPropertyReadAfterHeapObservationsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var source = StaticPropertyAfterHeapTypes + "public static class C { " + member + " }";
        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
