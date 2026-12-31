using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string FeedTypeInitLabel =
        "UnsupportedOperationKind: new source class [type initializer: static member initializers]";

    private static string FeedLambda(string ownerType, string lambda) =>
        ownerType + " public static class C { public static System.Func<D> F = " + lambda + "; }";

    private static CSharpCompilation CompileFeed(string source)
    {
        return CSharpCompilation.Create(
            "census-feed",
            [
                CSharpSyntaxTree.ParseText(
                    source,
                    new CSharpParseOptions(LanguageVersion.Default),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            ],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
    }

    private static void AssertLambdaLabels(string source, string[] expected, bool inner = false)
    {
        var compilation = CompileFeed(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var lambdas = compilation.SyntaxTrees.Single().GetRoot(token)
            .DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().ToArray();
        var node = inner
            ? lambdas.First(static lambda => lambda.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any())
            : lambdas.OrderBy(static lambda => lambda.Span.Length).First();
        var labels = BlockerCensus.Blockers(compilation, node, token);
        Assert.That(labels, Is.EqualTo(expected), string.Join(" ; ", labels));
    }

    [Test]
    public void AnonymousLambdaLeadingConstructionWithStaticMemberInitializersLowersExactly()
    {
        // M1: implicit constructor, static member initializer (StringBuilder).
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly System.Text.StringBuilder SB = new(\"x\"); }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void AnonymousLambdaLeadingExplicitConstructionLowersExactly()
    {
        // M3: explicit empty constructor, same initializer.
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly System.Text.StringBuilder SB = new(\"x\"); public D() { } }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void AnonymousLambdaLeadingEffectfulConstructionLowersExactly()
    {
        // M6: explicit empty constructor, effectful static initializer.
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly int V = System.Console.Read(); public D() { } }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void AnonymousLambdaFreshStaticInitializerStillLowersExactly()
    {
        // M2: fresh static initializer (already exact, unchanged).
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly object O = new object(); }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void AnonymousLambdaNonLeadingConstructionWithStaticMemberInitializersStaysRefused()
    {
        // N1: heap observation before the allocation inside the lambda (non-leading).
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly int V = System.Console.Read(); public D() { } }",
                "() => { System.Console.WriteLine(); return new D(); }"),
            [FeedTypeInitLabel]);
    }

    [Test]
    public void AnonymousLambdaExplicitStaticConstructorConstructionLowersExactly()
    {
        // N2: explicit static constructor, explicit empty instance constructor.
        AssertLambdaLabels(
            FeedLambda(
                "public class D { static D() { System.Console.WriteLine(); } public D() { } }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void NestedAnonymousLambdaLeadingConstructionLowersExactly()
    {
        // N3: inner lambda is the entry, leading allocation, effectful static initializer.
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly int V = System.Console.Read(); public D() { } }",
                "() => { System.Func<D> g = () => new D(); return g(); }"),
            ExactRow, inner: true);
    }

    [Test]
    public void AnonymousLambdaBareConstructionWithParsedStaticInitializerLowersExactly()
    {
        // Z3: bare construction, static initializer via Guid.Parse (framework call).
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly System.Guid G = System.Guid.Parse(\"00000000-0000-0000-0000-000000000001\"); }",
                "() => new D()"),
            ExactRow);
    }

    [Test]
    public void AnonymousLambdaObjectInitializerConstructionLowersExactly()
    {
        // Z1: object initializer on an implicit constructor. The construction
        // gates still refuse the opaque unknown-initializer path, but the
        // implicit-construction allocation admits the leading object through
        // the anonymous unchecked-initializer mark and stores the object
        // initializer afterwards, matching the method-host admission.
        AssertLambdaLabels(
            FeedLambda(
                "public class D { public static readonly System.Guid G = System.Guid.Parse(\"00000000-0000-0000-0000-000000000001\"); public int P { get; set; } }",
                "() => new D { P = 1 }"),
            ExactRow);
    }

    [Test]
    public void MethodHostConstructionWithStaticMemberInitializersLowersExactly()
    {
        // M5 control: same type as M3, method host (already exact, unchanged).
        var (compilation, declaration) = Compile(
            "public class D { public static readonly System.Text.StringBuilder SB = new(\"x\"); public D() { } } " +
            "public static class C { public static D Make() => new D(); }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
