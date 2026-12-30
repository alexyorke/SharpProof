using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        "public static class C { public static int M(System.Span<int> s) { int sum = 0; foreach (var x in s) sum += x; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.ReadOnlySpan<char> s) { int sum = 0; foreach (var c in s) sum += c; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.ReadOnlySpan<byte> s) { int sum = 0; foreach (int b in s) sum += b; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Item { public int V; } public static class C { public static int M(System.ReadOnlySpan<Item> s) { int sum = 0; foreach (var x in s) sum += x.V; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M<T>(System.ReadOnlySpan<T> s) { int n = 0; foreach (var x in s) n++; return n; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.ReadOnlySpan<(int a, int b)> s) { int sum = 0; foreach (var (a, b) in s) sum += a + b; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.Span<int> s) { var e = s.GetEnumerator(); int sum = 0; while (e.MoveNext()) sum += e.Current; return sum; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static void M(System.Span<int> s) { var e = s.GetEnumerator(); while (e.MoveNext()) e.Current = 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.Span<int[][]> s) { var e = s.GetEnumerator(); ref int[][] r = ref e.Current; e.MoveNext(); return r.Length; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.ReadOnlySpan<int> s) { var e = s.GetEnumerator(); ref readonly int r = ref e.Current; e.MoveNext(); return r; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Item { public int V; } public static class C { public static int M(System.ReadOnlySpan<Item> s) => s[0].V; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int M(System.Collections.Frozen.FrozenDictionary<string, int> d, string k) => d[k]; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class H { public static readonly int Seed = System.Environment.ProcessorCount; public static System.Collections.Generic.IEnumerable<int> Items() { yield return Seed; } } public class C { public static System.Collections.Generic.IEnumerable<int> M() { System.Console.WriteLine(); return H.Items(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class H { public static readonly int Seed = System.Environment.ProcessorCount; public async System.Collections.Generic.IAsyncEnumerable<int> Items() { await System.Threading.Tasks.Task.Yield(); yield return Seed; } } public class C { public System.Collections.Generic.IAsyncEnumerable<int> M(H h) { System.Console.WriteLine(); return h.Items(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public async System.Collections.Generic.IAsyncEnumerable<int> Items() { await System.Threading.Tasks.Task.Yield(); yield return 1; } public System.Collections.Generic.IAsyncEnumerable<int> M() => Items(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public partial class C { public partial System.Collections.Generic.IAsyncEnumerable<int> Items(); public System.Collections.Generic.IAsyncEnumerable<int> M() => Items(); } public partial class C { public async partial System.Collections.Generic.IAsyncEnumerable<int> Items() { await System.Threading.Tasks.Task.Yield(); yield return 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class C { System.Collections.Generic.IEnumerable<int> Items([System.Runtime.InteropServices.Optional] int x) { yield return x; } public System.Collections.Generic.IEnumerable<int> M() => Items(); }",
        "(lowers exactly)"
    )]
    public void SpanEnumeratorsAndIteratorCallsLowerInCensus(string source, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile(source, LanguageVersion.Preview);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(" ; ", labels));
    }
}
