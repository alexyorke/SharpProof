using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Analyzer;

namespace SharpProof.Analyzer.Test;

public sealed partial class ResourceBoundsTests
{
    private static ResourceBoundsAnalysis.Result AnalyzeSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);
        CompilationAssert.NoErrors(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var method = tree.GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(candidate => candidate.Identifier.ValueText == "Root");
        var model = compilation.GetSemanticModel(tree);
        return ResourceBoundsAnalysis.Analyze(
            (IMethodSymbol)model.GetDeclaredSymbol(method)!,
            method.Body is { } body ? model.GetOperation(body) : model.GetOperation(method.ExpressionBody!.Expression),
            TestContext.CurrentContext.CancellationToken
        );
    }

    [Test]
    public void SourceCallsSubstituteFormalParameterSizesBySymbol()
    {
        var result = AnalyzeSource(
            """
            public static class C {
                public static void Root(int n) { Leaf(n); }
                private static void Leaf(int count) {
                    for (int i=0; i<count; i++) { var a = new int[2]; }
                }
            }
            """
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("max(0, n)"));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("max(0, n)"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("(max(0, n) * 2)"));
    }

    [Test]
    public void AllocationArgumentsAreChargedOnceAndArrayLengthIsSubstituted()
    {
        var result = AnalyzeSource(
            """
            public static class C {
                public static void Root() { Leaf(new int[3]); }
                private static void Leaf(int[] data) {
                    for (int i=0; i<data.Length; i++) { var a = new int[2]; }
                }
            }
            """
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("3"));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("4"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("9"));
    }

    [Test]
    public void SourceCallsComposeInsideDependentLoops()
    {
        var result = AnalyzeSource(
            """
            public static class C {
                public static void Root(int n) { for(int i=0; i<n; i++) Leaf(i); }
                private static void Leaf(int m) { for(int j=0; j<m; j++) {} }
            }
            """
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("(max(0, n) * (1 + max(0, n)))"));
    }

    [TestCase("new int[] { Make(), 2 }")]
    [TestCase("new[] { Make(), 2 }")]
    public void InitializedArrayArgumentsRetainElementEffectsAndLength(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var result = AnalyzeSource(
            "public static class C { public static void Root() { Expand(" + argument + "); } "
                + "static int Make() { var scratch = new int[3]; return 1; } "
                + "static void Expand(int[] data) { var output = new int[data.Length]; } }"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("3"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("7"));
    }

    [TestCase("var data = new[] { System.Environment.TickCount, 2 };")]
    [TestCase("for (int i = 0; i < new[] { 1, 2 }.Length; i++) {}")]
    public void InitializedArraysWithUnchargedEffectsHaveNoPartialBound(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var result = Analyze("var prefix = new int[3]; " + body);

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
    }

    [Test]
    public void OmittedParamsArraysDoNotInventAnAllocation()
    {
        var result = AnalyzeSource(
            "public static class C { public static void Root() { Expand(); } static void Expand(params int[] data) {} }"
        );

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedOperation:ArrayCreation"));
    }

    [Test]
    public void NamedArgumentsAndMultiLevelSummariesCompose()
    {
        var result = AnalyzeSource(
            """
            public static class C {
                public static void Root() { Middle(b:3, a:2); Middle(a:1, b:4); }
                private static void Middle(int a, int b) { Leaf(b,a); }
                private static void Leaf(int size, int count) {
                    for(int i=0; i<count; i++) { var a = new byte[size]; }
                }
            }
            """
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("3"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("10"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CurrentReceiverSourceCallsSubstituteSizesAndChargeCalleeAllocations(bool explicitThis)
    {
        var result = AnalyzeSource(
            "public class C { public void Root(int n) { "
                + (explicitThis ? "this.Leaf(n);" : "Leaf(n);")
                + " } void Leaf(int count) { for(int i=0;i<count;i++) {var a=new int[2];} } }"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("max(0, n)"));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("max(0, n)"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("(max(0, n) * 2)"));
    }

    [TestCase("public void Root(C target) { target.Leaf(); } void Leaf() {}", "0", "0")]
    [TestCase("public static void Root(C target) { target.Leaf(3); } void Leaf(int size) { var data=new int[size]; }", "1", "3")]
    [TestCase(
        "public static void Root() { new C(new int[3]).Leaf(2); } public C(int[] scratch) {} void Leaf(int size) { var data=new int[size]; }",
        "2",
        "5"
    )]
    public void FixedInstanceDispatchIncludesReceiverAndCalleeCosts(string methods, string arrays, string elements)
    {
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(arrays);
        ArgumentNullException.ThrowIfNull(elements);

        var result = AnalyzeSource("public class C { " + methods + " }");

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo(arrays));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo(elements));
    }

    [TestCase("public static void Root() { Root(); }", "RecursiveCostUnknown")]
    [TestCase("public static void Root() { Leaf(); } static void Leaf() { Root(); }", "RecursiveCostUnknown")]
    [TestCase("public static void Root() { System.Console.WriteLine(1); }", "OpaqueCall")]
    [TestCase("public void Root() { Leaf(); } public virtual void Leaf() {}", "UnsupportedCall")]
    [TestCase("public static void Root(C target) { target.Leaf(); } public virtual void Leaf() {}", "UnsupportedCall")]
    [TestCase("public static void Root() { Make().Leaf(); } static C Make() { System.Console.WriteLine(); return new C(); } void Leaf() {}", "OpaqueCall")]
    [TestCase(
        "public static class D { static int[] Hidden = new int[4]; public static void Leaf() {} } public static void Root() { D.Leaf(); }",
        "CallTypeInitializationUnknown"
    )]
    [TestCase(
        "static int[] Hidden = new int[4]; public static void Root() { Leaf(); } static void Leaf() {}",
        "EntryTypeInitializationUnknown"
    )]
    [TestCase(
        "public static void Root(int n) { Leaf(n+1); } static void Leaf(int x) { for(int i=0; i<x; i++) {} }",
        "UnsupportedLoopBound"
    )]
    [TestCase("public static void Root(int n) { Leaf(ref n); } static void Leaf(ref int x) {}", "UnsupportedCall")]
    public void UnsupportedCallBoundariesStayExplicit(string methods, string reason)
    {
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(reason);

        var result = AnalyzeSource("public class C { " + methods + " }");

        Assert.That(result.Proven, Is.False);
        Assert.That(result.UnknownReason, Is.EqualTo(reason));
        Assert.That(result.Bounds, Is.Null);
    }

    [TestCase("var before=new int[2]; Leaf(System.Math.Abs(n),new int[3]);")]
    [TestCase("Leaf(System.Math.Abs(n),new int[3]); var after=new int[2];")]
    [TestCase("var before=new int[2]; Other(new int[3],System.Math.Abs(n));")]
    public void UnsupportedArgumentCostsDiscardTheWholeSourceCallBound(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = AnalyzeSource(
            "public static class C { public static void Root(int n) { "
                + body
                + " } static void Leaf(int count,int[] values) {var inside=new int[4];} "
                + "static void Other(int[] values,int count) {var inside=new int[4];} }"
        );

        Assert.That(result.Proven, Is.False);
        Assert.That(result.UnknownReason, Is.EqualTo("OpaqueCall"));
        Assert.That(result.Bounds, Is.Null);
    }

    [Test]
    public async Task AnEditorCalleeWithoutABodyCannotPublishSourceCallBounds()
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            "public static class C { " + "public static void Root() {var before=new int[2]; Leaf();} static void Leaf(); }",
            []
        );

        Assert.That(compilation.GetDiagnostics().Any(static diagnostic => diagnostic.Id == "CS0501"), Is.True);

        var tree = compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static candidate => candidate.Identifier.ValueText == "Root");
        var model = compilation.GetSemanticModel(tree);
        var result = ResourceBoundsAnalysis.Analyze(
            (IMethodSymbol)model.GetDeclaredSymbol(method)!,
            model.GetOperation(method.Body!),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Proven, Is.False);
        Assert.That(result.UnknownReason, Is.EqualTo("MissingCalleeBody"));
        Assert.That(result.Bounds, Is.Null);
    }

    [Test]
    public void RepeatedCallExpansionSharesTheRootBudget()
    {
        var methods = string.Concat(
            Enumerable.Range(0, 13).Select(index => $"static void M{index}() {{ M{index + 1}(); M{index + 1}(); }}")
        );
        var result = AnalyzeSource("public class C { public static void Root() { M0(); } " + methods + " static void M13() {} }");

        Assert.That(result.UnknownReason, Is.EqualTo("AnalysisBudgetExceeded"));
        Assert.That(result.Bounds, Is.Null);
    }

    [TestCase(false, "0")]
    [TestCase(true, "1")]
    public void ConditionalCallElisionIncludesArgumentAllocations(bool defined, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var source =
            (defined ? "#define RESOURCE_RUNTIME\n" : "")
            + """
                public static class C {
                    [System.Diagnostics.Conditional("RESOURCE_RUNTIME")]
                    static void Sink(int[] values) {}
                    public static void Root() { Sink(new int[4]); }
                }
                """;
        var result = AnalyzeSource(source);

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo(expected));
    }

    [Test]
    public void CompilerElidedContractArgumentsDoNotAddRuntimeCosts()
    {
        var result = AnalyzeSource(
            """
            public static class C {
                public static void Root() { SharpProof.Attributes.Contract.Requires(new int[4].Length == 4); }
            }
            """
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("0"));
    }
}
