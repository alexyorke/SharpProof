using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public static int M(Cell[] a, int i) { ref int n = ref a[i].Number; return n; }")]
    [TestCase("public static int M(Cell[,] a, int i, int j) { ref int n = ref a[i,j].Item.Value; n++; return n; }")]
    [TestCase("public static int M(Cell[,] a, int i, int j) { ref readonly int n = ref a[i,j].Item.Value; return n; }")]
    [TestCase("public static void M(Cell[,] a, int i, int j) { ref Item n = ref a[i,j].Item; n.Value = 2; }")]
    public void RefLocalsForFieldsOfStructArrayElementsLowerExactly(string member)
    {
        const string types = """
            public struct Item { public int Value; }
            public struct Cell { public int Number; public Item Item; }
            public static class C {
            """;
        var (compilation, declaration) = Compile(types + member + "}");
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
