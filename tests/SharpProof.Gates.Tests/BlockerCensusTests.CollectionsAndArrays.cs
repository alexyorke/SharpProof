using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public static int M(int a) { System.ReadOnlySpan<int> s = [a, 1]; return s.Length; }")]
    [TestCase("public static int M(byte a) { System.Span<byte> s = [a, 2]; return s.Length; }")]
    [TestCase("public static int M() { System.ReadOnlySpan<char> s = []; return s.Length; }")]
    [TestCase("public static int M(System.ReadOnlySpan<char> a) { System.ReadOnlySpan<char> s = [..a, 'x']; return s.Length; }")]
    [TestCase("public static int[] M(int[] a, int n) => [..a, n++];")]
    [TestCase("public static System.Collections.Generic.List<int> M(int[] a, int[] b, int n) => [..a, n++, ..b];")]
    [TestCase("public static System.Collections.Generic.IReadOnlyList<int> M(System.Collections.Generic.IEnumerable<int> a, int n) => [..a, n++];")]
    [TestCase("public static int M(int[] a, int n) { System.ReadOnlySpan<int> s = [..a, n++]; return s.Length; }")]
    [TestCase("public static int M(string text) => System.MemoryExtensions.IndexOfAny(text, ['/', '\\\\']);")]
    [TestCase("static int Sum(params System.ReadOnlySpan<int> values) => values.Length; public static int M(int a, int b) => Sum(a, b);")]
    [TestCase("public static System.Collections.Immutable.ImmutableArray<int> M(int a) => [a, 1];")]
    [TestCase(
        "[System.Runtime.CompilerServices.CollectionBuilder(typeof(SmallList), nameof(SmallList.Create))] "
            + "public readonly struct SmallList : System.Collections.Generic.IEnumerable<int> "
            + "{ public static SmallList Create(System.ReadOnlySpan<int> items) => default; "
            + "  public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; "
            + "  System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; } "
            + "public static SmallList M(int a) => [a, 2];"
    )]
    [TestCase("public sealed class Bag : System.Collections.Generic.List<int> { } public static Bag M() => [];")]
    [TestCase("public sealed class DerivedBag : BaseBag { } public class BaseBag : System.Collections.Generic.List<int> { } public static DerivedBag M() => [];")]
    [TestCase("public static System.Text.Json.Nodes.JsonArray M(int a) => [a, 2];")]
    [TestCase("public static int[][] M() => [];")]
    [TestCase("public static dynamic[] M() => [];")]
    [TestCase("public static byte[] M(long length) => new byte[length];")]
    [TestCase("public static byte[] M(uint length) => new byte[length];")]
    [TestCase("public static byte[] M(ulong length) => new byte[length];")]
    [TestCase("public static byte[] M(System.IO.Stream stream) => new byte[stream.Length];")]
    [TestCase("public static byte[,] M(long rows, long columns) => new byte[rows, columns];")]
    [TestCase("public sealed class Item { } static int Take(Item[] items) => items.Length; public static int M(Item a, Item b) => Take(new[] { a, b });")]
    [TestCase("public sealed class Item { } public sealed class Group { public Group(Item[] items) { } } public static Group M(Item a, Item b) => new Group(new[] { a, b });")]
    [TestCase("public sealed class Item { } public static Item[] M(Item a) => new Item[] { a, null };")]
    [TestCase("public sealed class Item { } public static Item[,] M(Item a, Item b) => new Item[,] { { a, b } };")]
    [TestCase("public struct Entry { public int X; } public static Entry[,] M(Entry a, Entry b) => new Entry[,] { { a, b } };")]
    [TestCase("public static double[,,] M(double x) => new double[,,] { { { x, 1.0 } } };")]
    [TestCase("public static System.Collections.Generic.KeyValuePair<string, int>?[] M(System.Collections.Generic.KeyValuePair<string, int> pair) => new System.Collections.Generic.KeyValuePair<string, int>?[] { pair, null };")]
    [TestCase("public static void M(double[,] matrix, int r, int c, bool flag, double a, double b) { matrix[r, c] = flag ? a : b; }")]
    [TestCase("public static void M(float[,] matrix, int r, int c, bool flag, float a, float b) { matrix[r, c] = flag ? a : b; }")]
    [TestCase("public static void M(double[] values, double x) { values[^1] = x; }")]
    [TestCase("public static void M(double[] values, bool flag, double a, double b) { values[^1] = flag ? a : b; }")]
    [TestCase("public static void M(double[] values, System.Index index, double x) { values[index] = x; }")]
    public void CollectionExpressionsArraysAndFloatingElementStoresLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
