using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        "public static class C { public static int M(int n) { void F(out int z) { z = n + 1; } F(out int r); return r; } }",
        "UnsupportedOperationKind: call source class instance ref/out [same-type]"
    )]
    [TestCase(
        "public static class C { public static int M(int n) { int F(ref int z) => z + n; return F(ref n); } }",
        "UnsupportedOperationKind: call source class instance ref/out [same-type]"
    )]
    [TestCase(
        """
        public interface IPattern<T> { }
        public sealed class Bucket<T> : IPattern<T> { public Bucket(string s, int m) { } }
        public sealed class Builder<T, B> { public Builder(object o, System.Func<B> f) { } public void Parse(string s) { } public void Validate() { } public IPattern<T> Build(object o) => null; }
        public class Info { public string ShortPattern => "d"; }
        public sealed class Pattern<T> { private readonly string templateValue = "x"; private readonly int twoDigitYearMax = 99;
            public IPattern<T> ParsePattern(string patternText, Info formatInfo)
            {
                if (patternText.Length == 1) { return patternText[0] switch { 'd' => ParseNoStandardExpansion(formatInfo.ShortPattern), _ => throw new System.Exception() }; }
                return ParseNoStandardExpansion(patternText);
                IPattern<T> ParseNoStandardExpansion(string p)
                {
                    var b = new Builder<T, Bucket<T>>(formatInfo, () => new Bucket<T>(templateValue, twoDigitYearMax));
                    b.Parse(p); b.Validate(); return b.Build(templateValue);
                }
            } }
        """,
        "UnsupportedOperationKind: call source class instance [same-type]"
    )]
    public void ASourceCallToALocalFunctionIsChargedToTheLocalBody(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(label);

        var (compilation, declaration) = Compile(source);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var labels = BlockerCensus.Blockers(compilation, declaration, cancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
        Assert.That(
            BlockerCensus.RootCause(compilation, declaration, cancellationToken),
            Is.EqualTo("UnsupportedCallable: captures state or nests a function")
        );
    }

    [Test]
    public void AnEscapedLocalFunctionStaysRefusedInTheCensus()
    {
        var (compilation, declaration) = Compile(
            "public static class C { public static int M(int n) { int y = n; int F() { y++; return y; } System.Func<int> f = F; return f(); } }"
        );
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var labels = BlockerCensus.Blockers(compilation, declaration, cancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { "UnsupportedOperationKind: MethodReference" }), string.Join(" ; ", labels));
        Assert.That(
            BlockerCensus.RootCause(compilation, declaration, cancellationToken),
            Is.EqualTo("UnsupportedOperationKind: MethodReference")
        );
    }

    [TestCase("public static class C { public static int M(int x) { int F(int y) => y + 1; return F(x); } }")]
    [TestCase("public static class C { public static int M(int n) { int F() => n; return F(); } }")]
    [TestCase("public static class C { public static int M(int x) { int F(int y) => y <= 0 ? 0 : F(y - 1); return F(x); } }")]
    [TestCase("public static class C { public static int M(int n) { void F(ref int z) { z++; } F(ref n); return n; } }")]
    [TestCase(
        "using System.Collections.Generic; public static class C { public static int M(int n) { IEnumerable<int> F() { yield return n; } int s = 0; foreach (var v in F()) s += v; return s; } }"
    )]
    [TestCase("public static class C { public static int M(int x) { static int F(int y) => y + 1; return F(x); } }")]
    public void CallsToLowerableLocalFunctionsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
