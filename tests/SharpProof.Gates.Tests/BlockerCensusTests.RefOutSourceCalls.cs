using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        "public struct S { public int X; static void Step(ref int n) { var r = __makeref(n); n++; } public static int M(int x) { Step(ref x); return x; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public double X; static void Add(in S a, in S b, out S r) { int m = 0; var p = __makeref(m); r = default; } public S M(in S other) { Add(in this, in other, out var r); return r; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public int X; static void Reset(ref S s) { var r = __makeref(s); s = default; } public void M() => Reset(ref this); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct R { public static bool TryRead(System.ReadOnlySpan<char> s, out int n) { int m = 0; var r = __makeref(m); n = s.Length; return true; } } public static class C { public static bool M(System.ReadOnlySpan<char> s, out int n) => R.TryRead(s, out n); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class P { private static readonly int Seed = System.Environment.ProcessorCount; public static bool TryParse(string s, out int n) { n = Seed; return s != null; } } public static class C { public static int M(string s) { if (!P.TryParse(s, out var n)) throw new System.FormatException(); return n; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class B { public int Count; } public static class P { private static readonly int Seed = System.Environment.ProcessorCount; public static bool TryParse(string s, out int n) { n = Seed; return s != null; } } public static class C { public static int M(B b, string s) { int c = b.Count; return P.TryParse(s, out var n) ? c + n : c; } }",
        "UnsupportedOperationKind: call source class static ref/out [type-initializer]"
    )]
    [TestCase(
        "public static class C { public static int M(int x) { static void Step(ref int n) { var r = __makeref(n); n++; } Step(ref x); return x; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class B { public string? Name; } public static class C { static bool TryGet(string k, out string? v) { int m = 0; var r = __makeref(m); v = k; return true; } public static bool M(B b, string k) => TryGet(k, out b.Name); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct V { public readonly int N; } public static class C { static int Combine(in V a, in V b) { int m = 0; var r = __makeref(m); return a.N + b.N; } public static int M(in V a) => Combine(in a, in a); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class C { static int Split(in int x, out int rest, int scale) { rest = x % scale; return x / scale; } public static int M(int x) { int n = x; return Split(n, out n, 10) + Split(n, out n, 2); } }",
        "(lowers exactly)"
    )]
    public void SourceStaticRefOutAndInvalidOperationFallbackCasesLowerInCensus(string source, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(" ; ", labels));
    }
}
