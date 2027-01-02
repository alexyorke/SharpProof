using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryLoweringLimitTests
{
    [Test]
    public async Task ExceedingRegionStepBudgetReportsConstructionLimitExceededInsteadOfUnsupportedControlFlow()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Fixture
            {
                private static void Step0(ref int n)
                {
                    if (n > 1) { n -= 1; }
                    if (n > 2) { n -= 2; }
                    if (n > 3) { n -= 3; }
                    if (n > 4) { n -= 4; }
                }
                private static void Step1(ref int n) { Step0(ref n); Step0(ref n); }
                private static void Step2(ref int n) { Step1(ref n); Step1(ref n); }
                private static void Step3(ref int n) { Step2(ref n); Step2(ref n); }
                private static void Step4(ref int n) { Step3(ref n); Step3(ref n); }
                private static void Step5(ref int n) { Step4(ref n); Step4(ref n); }
                private static void Step6(ref int n) { Step5(ref n); Step5(ref n); }
                private static void Step7(ref int n) { Step6(ref n); Step6(ref n); }
                private static void Step8(ref int n) { Step7(ref n); Step7(ref n); }
                private static void Step9(ref int n) { Step8(ref n); Step8(ref n); }
                private static void Step10(ref int n) { Step9(ref n); Step9(ref n); }

                public static int Target(int n)
                {
                    Contract.Requires(n >= 0);
                    Step10(ref n);
                    return n;
                }
            }
            """;

        var compilation = AnalyzerTestHost.CreateCompilation(source, ["SP0047"]);
        CompilationAssert.NoErrors(compilation);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            compilation,
            "contracts",
            analyzer: new SharpProofAnalyzer(factory),
            allowCompilationErrors: true
        );

        Assert.That(factory.Session, Is.Not.Null);
        var actual = (CSharpCompilation)factory.Session!.Compilation;
        var root = await actual.SyntaxTrees.Single().GetRootAsync().ConfigureAwait(false);
        var declaration = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var method = (IMethodSymbol)actual.GetSemanticModel(declaration.SyntaxTree).GetDeclaredSymbol(declaration)!;
        var (body, gap) = AdvisoryLowering.Lower(actual, method, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(body, Is.Null);
        Assert.That(gap, Is.EqualTo("Lowering:ConstructionLimitExceeded"));

        Assert.That(factory.GetNamedOutcome("Target"), Is.EqualTo(AnalyzerSemanticOutcome.Abstained));
        var sp0047 = diagnostics.Single(diagnostic => diagnostic.Id == "SP0047");
        var message = sp0047.GetMessage();
        Assert.That(message, Does.Contain("Advisory:Lowering:ConstructionLimitExceeded"));
        Assert.That(message, Does.Not.Contain("UnsupportedControlFlow"));
    }

    [Test]
    public async Task SmallRefHelperChainStillLowersExactWithoutConstructionLimit()
    {
        const string source = """
            public static class Fixture
            {
                private static void Step0(ref int n)
                {
                    if (n > 1) { n -= 1; }
                    if (n > 2) { n -= 2; }
                }
                private static void Step1(ref int n) { Step0(ref n); Step0(ref n); }

                public static int Target(int n)
                {
                    Step1(ref n);
                    return n;
                }
            }
            """;

        var compilation = AnalyzerTestHost.CreateCompilation(source, ["SP0047"]);
        CompilationAssert.NoErrors(compilation);

        var root = await compilation.SyntaxTrees.Single().GetRootAsync().ConfigureAwait(false);
        var declaration = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var method = (IMethodSymbol)compilation.GetSemanticModel(declaration.SyntaxTree).GetDeclaredSymbol(declaration)!;
        var (body, gap) = AdvisoryLowering.Lower(compilation, method, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(gap, Is.Null);
        Assert.That(body, Is.Not.Null);
        Assert.That(body!.Lowering.IsExact, Is.True);
        Assert.That(body.Lowering.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public async Task GenuineUnsupportedControlFlowStillReportsUnsupportedControlFlow()
    {
        const string source = """
            public static class Fixture
            {
                public static void Target(bool flag, int[] a, int[] b)
                {
                    (flag ? ref a[0] : ref b[0]) = 1;
                }
            }
            """;

        var compilation = AnalyzerTestHost.CreateCompilation(source, ["SP0047"]);
        CompilationAssert.NoErrors(compilation);

        var root = await compilation.SyntaxTrees.Single().GetRootAsync().ConfigureAwait(false);
        var declaration = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var method = (IMethodSymbol)compilation.GetSemanticModel(declaration.SyntaxTree).GetDeclaredSymbol(declaration)!;
        var (body, gap) = AdvisoryLowering.Lower(compilation, method, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(body, Is.Null);
        Assert.That(gap, Is.EqualTo("Lowering:UnsupportedControlFlow"));
    }
}
