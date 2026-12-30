using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public static ref Cell M(Cell[] cells, ulong index) => ref cells[index];")]
    [TestCase("public static ref readonly Cell M(Cell[] cells, ulong index) => ref cells[index];")]
    [TestCase("public static ref Cell M(Record<int>[] rows, ulong index) => ref rows[index].Header;")]
    [TestCase("public static ref T M<T>(Record<T>[] rows, ulong index) => ref rows[index].Value;")]
    public void UnsignedStructElementAddressesLowerExactly(string member)
    {
        const string types = """
            public struct Cell { public int Number; public int[] Data; }
            public struct Record<T> { public Cell Header; public T Value; }
            public static class C {
            """;
        var (compilation, declaration) = Compile(types + member + "}");
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
