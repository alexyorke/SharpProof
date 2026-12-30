using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        "public static class C { public static string M(string a, string b) => string.Join(\",\", a, b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b) => string.Join(',', a, b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(int a, int b) => string.Join(\",\", a, b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(int a, int b) => string.Join(',', a, b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b) => string.Join(\",\", [a, b]); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(int a, int b, int c, int d) => string.Format(\"{0}{1}{2}{3}\", a, b, c, d); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(int a, int b, int c, int d) => string.Format(System.Globalization.CultureInfo.InvariantCulture, \"{0}{1}{2}{3}\", a, b, c, d); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(System.Text.CompositeFormat f, int a, int b, int c, int d) => string.Format(null, f, a, b, c, d); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, string c, string d, string e) => string.Concat(a, b, c, d, e); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(int a, int b, int c, int d, int e) => string.Concat(a, b, c, d, e); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b) => string.Concat([a, b]); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"{a}:{(f ? a : b)}:{a + b}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"{a}:{(f ? a : b)}:{$\"{a}{b}\"}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, string c, bool f) => $\"{a}:{b}:{(f ? a : b) + c}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"prefix {a} \" + $\"middle {b} {(f ? a : b)} end {a}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"a {a} b \" + $\"c {b} d \" + $\"e {a} {(f ? a : b)} f {b}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"a {a} b {b} c \" + $\"d {a} {(f ? a : b)} e \" + $\"f {b} g\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"prefix {a} {(f ? a : b)} mid {b} \" + $\"end {a}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => $\"{a}:{(f ? a : b)}:{b}\" + \"!\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f, bool g) => $\"{a}:{(f ? a : b)}:{b}\" + (g ? a : b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool g) => $\"a {a} b {b} c\" + (g ? a : b); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string s, string a, string b, bool f) { s += $\"{a}:{(f ? a : b)}:{b}\"; return s; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(System.Span<char> s, bool f) => $\"{s}:{(f ? 1 : 2)}\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static string M(string a, string b, bool f) => a + $\"{a}:{(f ? a : b)}:{b}\"; }",
        "UnsupportedControlFlow: binary Add on System_String"
    )]
    public void InterpolationControlFlowAndStaticStringSpanCasesLowerInCensus(string source, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile(source);
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(" ; ", labels));
    }
}
