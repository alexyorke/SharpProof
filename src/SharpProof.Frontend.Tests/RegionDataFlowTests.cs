using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A region's data-flow analysis is computed once per model and shared by every frame and attempt.
[TestFixture]
public sealed class RegionDataFlowTests
{
    [Test]
    public async Task ExpressionIsAnalyzedOnceAndSharedBetweenRequests()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(int n) { System.Func<int> f = () => n; } }");
        var model = compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LambdaExpressionSyntax>()
            .Single();
        var first = RegionDataFlow.Analyze(model, lambda);

        Assert.That(first, Is.Not.Null);
        Assert.That(first!.Succeeded, Is.True);
        Assert.That(first.CapturedInside.Select(static symbol => symbol.Name).Single(), Is.EqualTo("n"));
        Assert.That(RegionDataFlow.Analyze(model, lambda), Is.SameAs(first));
    }

    [Test]
    public async Task StatementIsAnalyzed()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { System.GC.KeepAlive(n); } Local(); } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single();
        var analysis = RegionDataFlow.Analyze(model, local);

        Assert.That(analysis!.CapturedInside.Select(static symbol => symbol.Name).Single(), Is.EqualTo("n"));
        Assert.That(RegionDataFlow.Analyze(model, local), Is.SameAs(analysis));
    }

    [Test]
    public async Task ConstructorInitializerIsAnalyzed()
    {
        var (compilation, tree) = Compile("public sealed class C { public C(int x) : this(x, x) { } public C(int x, int y) { } }");
        var model = compilation.GetSemanticModel(tree);
        var initializer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorInitializerSyntax>()
            .Single();
        var analysis = RegionDataFlow.Analyze(model, initializer);

        Assert.That(analysis!.Succeeded, Is.True);
        Assert.That(RegionDataFlow.Analyze(model, initializer), Is.SameAs(analysis));
    }

    [Test]
    public async Task ModelsOfDifferentCompilationsKeepTheirOwnAnalyses()
    {
        const string source = "public static class C { public static void Target(int n) { System.Func<int> f = () => n; } }";
        var (firstCompilation, firstTree) = Compile(source);
        var (secondCompilation, secondTree) = Compile(source);
        var first = RegionDataFlow.Analyze(
            firstCompilation.GetSemanticModel(firstTree),
            (await firstTree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<LambdaExpressionSyntax>()
                .Single()
        );
        var second = RegionDataFlow.Analyze(
            secondCompilation.GetSemanticModel(secondTree),
            (await secondTree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<LambdaExpressionSyntax>()
                .Single()
        );

        Assert.That(second, Is.Not.SameAs(first));
    }

    [Test]
    public async Task RegionOfAnotherKindIsRefused()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(int n) { } }");
        var parameters = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ParameterListSyntax>()
            .Single();

        Assert.Throws<InvalidCastException>((System.Action)(() => RegionDataFlow.Analyze(compilation.GetSemanticModel(tree), parameters)));
    }

    private static (CSharpCompilation Compilation, SyntaxTree Tree) Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "RegionDataFlow",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        return (compilation, tree);
    }
}
