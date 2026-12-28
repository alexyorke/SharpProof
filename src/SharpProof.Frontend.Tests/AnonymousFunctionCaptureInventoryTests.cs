using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousFunctionCaptureInventoryTests
{
    [TestCase(
        "public static class C { public static void Target(int n) { int x = 5; System.Action a = () => System.GC.KeepAlive(n); System.Action b = () => System.GC.KeepAlive(x); } }",
        "n,x"
    )]
    [TestCase(
        "public static class C { public static void Target(int n) { int x = 5; void Local() { System.GC.KeepAlive(n); } System.Action a = () => System.GC.KeepAlive(x); } }",
        "n,x"
    )]
    [TestCase("public static class C { public static void Target(int n) { System.Func<System.Func<int>> a = () => () => n; } }", "n")]
    [TestCase(
        "public static class C { public static void Target(int n) { if (false) { System.Action a = () => System.GC.KeepAlive(n); } } }",
        "n"
    )]
    [TestCase(
        "public static class C { public static void Target(int n) { System.Action a = () => { void Local() { System.GC.KeepAlive(n); } Local(); }; } }",
        "n"
    )]
    [TestCase(
        "public static class C { public static void Target(int n) { System.Action a = () => { if (false) { void Local() { System.GC.KeepAlive(n); } Local(); } }; } }",
        "n"
    )]
    [TestCase("public class C(int field) { public System.Action Target(int n) => () => System.GC.KeepAlive(field + n); }", "n")]
    [TestCase(
        "public static class C { public static void Target() { System.Func<System.Func<int>> a = () => { int nested = 5; return () => nested; }; } }",
        ""
    )]
    [TestCase(
        "using System.Linq; public static class C { public static void Target(int n) { var query = from item in new[] { 1 } select item + n; System.Action a = () => { }; } }",
        "n"
    )]
    public async Task CollectsOwnerStorageFromAllNestedFunctions(string source, string expected)
    {
        var (compilation, owner) = await SubjectAsync(source);

        Assert.That(compilation.GetDiagnostics().Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);

        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(
            owner,
            compilation,
            static () => { },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(captured.IsDefault, Is.False);
        Assert.That(string.Join(",", captured.Select(static symbol => symbol.Name).Order(StringComparer.Ordinal)), Is.EqualTo(expected));
    }

    [Test]
    public async Task ExcessivelyLargeOwnerCannotProduceAnIncompleteCaptureInventory()
    {
        var declarations = string.Concat(Enumerable.Range(0, 1500).Select(static index => $"int x{index} = {index}; "));
        var (compilation, owner) = await SubjectAsync(
            "public static class C { public static void Target(int n) { "
                + declarations
                + "System.Action a = () => System.GC.KeepAlive(n); } }"
        );
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(
            owner,
            compilation,
            static () => { },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(captured.IsDefault, Is.True);
    }

    [Test]
    public async Task SessionReusesPaidInventoryAndDiscardsItWhenWorkIsGivenBack()
    {
        var (compilation, owner) = await SubjectAsync(
            "public static class C { public static void Target(int n) { System.Action a = () => System.GC.KeepAlive(n); } }"
        );
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);
        var mark = session.Mark();
        var spent = 0;
        void Charge()
        {
            spent++;
            Assert.That(session.Spend(), Is.True);
        }
        var first = session.CapturedStorage(owner, Charge);
        var paid = spent;
        var second = session.CapturedStorage(owner, Charge);

        Assert.That(first.IsDefault, Is.False);
        Assert.That(second, Is.EqualTo(first));
        Assert.That(paid, Is.GreaterThan(0));
        Assert.That(spent, Is.EqualTo(paid));
        session.Refund(mark);

        Assert.That(session.CapturedStorage(owner, Charge), Is.EqualTo(first));
        Assert.That(spent, Is.EqualTo(2 * paid));
    }

    [Test]
    public async Task SessionKeepsDistinctConstructedGenericOwnersSeparate()
    {
        var (compilation, owner) = await SubjectAsync(
            "public static class C { public static void Target<T>(T n) { System.Action a = () => System.GC.KeepAlive(n); } }"
        );
        var firstOwner = owner.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        var secondOwner = owner.Construct(compilation.GetSpecialType(SpecialType.System_String));
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);
        var spent = 0;
        void Charge()
        {
            spent++;
        }

        Assert.That(session.CapturedStorage(firstOwner, Charge).IsDefault, Is.False);

        var paid = spent;

        Assert.That(session.CapturedStorage(firstOwner, Charge).IsDefault, Is.False);
        Assert.That(spent, Is.EqualTo(paid));
        Assert.That(session.CapturedStorage(secondOwner, Charge).IsDefault, Is.False);
        Assert.That(spent, Is.EqualTo(2 * paid));
    }

    [Test]
    public async Task SessionCachesIncompleteInventoryWithoutPublishingIt()
    {
        var (compilation, _) = await SubjectAsync("public static class C { public static void Target(int n) { } }");
        var (_, foreignOwner) = await SubjectAsync(
            "public static class C { public static void Target(int n) { System.Action a = () => System.GC.KeepAlive(n); } }"
        );
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);

        Assert.That(session.CapturedStorage(foreignOwner, static () => { }).IsDefault, Is.True);
        Assert.That(session.CapturedStorage(foreignOwner, static () => { }).IsDefault, Is.True);
    }

    [TestCase("=> () => input;", true)]
    [TestCase("{ int[] a=new int[1]; a[0]=1; return () => input; }", true)]
    [TestCase("{ System.Action first=()=>System.GC.KeepAlive(input); return () => input; }", false)]
    [TestCase("{ var query=from item in new[]{1} select input; return () => input; }", false)]
    [TestCase("{ using var cleanup=new System.IO.MemoryStream(); return () => input; }", false)]
    [TestCase("{ try { } finally { } return () => input; }", false)]
    [TestCase("{ object other=input; Change(ref other); return () => input; }", false)]
    [TestCase("{ void Local()=>System.GC.KeepAlive(input); return () => input; }", false)]
    public async Task ImmediateReturnRequiresAnUnexposedFrame(string body, bool admitted)
    {
        var source =
            "using System.Linq; public static class C { static void Change(ref object x) { x=new object(); } "
            + "public static System.Func<object> Target(object input) "
            + body
            + " }";
        var (compilation, owner) = await SubjectAsync(source);

        Assert.That(compilation.GetDiagnostics().Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);

        var declaration = await owner.DeclaringSyntaxReferences[0].GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var creation = model.GetOperation(declaration)!.Descendants().OfType<IDelegateCreationOperation>().Last();

        Assert.That(
            AnonymousFunctionCreation.IsUnexposedImmediateReturn(
                creation,
                owner,
                static () => { },
                TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo(admitted)
        );
    }

    [TestCase("System.Action a = () => { void Local() { System.GC.KeepAlive(n); } Local(); };", true)]
    [TestCase("void Local() { System.GC.KeepAlive(n); } System.Action a = () => Local();", false)]
    public async Task LocalCaptureIsInspectedSeparatelyFromTheOuterLambda(string body, bool outerCaptures)
    {
        var (compilation, owner) = await SubjectAsync("public static class C { public static void Target(int n) { " + body + " } }");
        var declaration = await owner.DeclaringSyntaxReferences[0].GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var outer = declaration.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Single();
        var local = declaration.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();

        Assert.That(model.AnalyzeDataFlow(outer)!.CapturedInside.Any(static symbol => symbol.Name == "n"), Is.EqualTo(outerCaptures));
        Assert.That(model.AnalyzeDataFlow(local)!.CapturedInside.Any(static symbol => symbol.Name == "n"), Is.True);
    }

    [TestCase(
        "public static class C { public static void Target(int n) { int x = 5; System.Action a = () => System.GC.KeepAlive(n); System.Action b = () => System.GC.KeepAlive(x); } }",
        "n,x"
    )]
    [TestCase(
        "public static class C { public static void Target(int n) { void Local() { System.GC.KeepAlive(n); } System.Action a = () => Local(); } }",
        "n"
    )]
    [TestCase(
        "public static class C { public static void Target(int n) { System.Action a = () => { if (false) { void Local() { System.GC.KeepAlive(n); } Local(); } }; } }",
        "n"
    )]
    [TestCase("public class C(int field) { public System.Action Target(int n) => () => System.GC.KeepAlive(field + n); }", "n")]
    [TestCase(
        "public static class C { public static void Target() { System.Func<System.Func<int>> a = () => { int nested = 5; return () => nested; }; } }",
        ""
    )]
    public async Task WholeOwnerDataFlowFindsCapturedOwnerStorage(string source, string expected)
    {
        var (compilation, owner) = await SubjectAsync(source);
        var declaration = (MethodDeclarationSyntax)
            await owner.DeclaringSyntaxReferences[0].GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var flow = declaration.Body is { } block
            ? model.AnalyzeDataFlow(block)
            : model.AnalyzeDataFlow(declaration.ExpressionBody!.Expression);

        Assert.That(flow, Is.Not.Null);
        Assert.That(flow!.Succeeded, Is.True);

        var captured = flow.CapturedInside.Where(symbol =>
            symbol is ILocalSymbol or IParameterSymbol { IsThis: false }
            && SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, owner)
        );

        Assert.That(string.Join(",", captured.Select(static symbol => symbol.Name).Order(StringComparer.Ordinal)), Is.EqualTo(expected));
    }

    [TestCase("x", true)]
    [TestCase("y", false)]
    public async Task AVariableOfANestedFunctionIsCapturedWhenItsOwnLambdaUsesIt(string name, bool captured)
    {
        var (compilation, owner) = await SubjectAsync(
            "public static class C { public static void Target() { void Local() { int x = 0; int y = 0; "
                + "System.Action a = () => System.GC.KeepAlive(x); } System.Action b = () => Local(); } }"
        );
        var declaration = await owner.DeclaringSyntaxReferences[0].GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var variable = declaration.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(item => item.Identifier.ValueText == name);
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);

        Assert.That(session.MayBeCaptured(model.GetDeclaredSymbol(variable)!, declaration, static () => { }), Is.EqualTo(captured));
    }

    [TestCase(
        "public static class C { public static System.Func<int> Target = () => { int x = 0; System.Threading.Interlocked.Increment(ref x); return x; }; }",
        false
    )]
    [TestCase(
        "public static class C { public static System.Func<int> Target = () => { int x = 0; System.Threading.Interlocked.Increment(ref x); System.Func<int> f = () => x; return f(); }; }",
        true
    )]
    public async Task AVariableOfALambdaInAFieldInitializerHasNoMethodToScan(string source, bool captured)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "FieldLambda",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var call = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .First();
        var variable = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<VariableDeclaratorSyntax>()
            .Single(static item => item.Identifier.ValueText == "x");
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);
        var symbol = compilation.GetSemanticModel(tree).GetDeclaredSymbol(variable)!;

        Assert.That(session.MayBeCaptured(symbol, call, static () => { }), Is.EqualTo(captured));
    }

    [Test]
    public async Task AVariableOfAFieldInitializerCountsAsCaptured()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { public static int Target = int.TryParse(\"1\", out var x) ? x : 0; }",
            new CSharpParseOptions(LanguageVersion.CSharp12)
        );
        var compilation = CSharpCompilation.Create(
            "FieldVariable",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var call = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var designation = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<SingleVariableDesignationSyntax>()
            .Single();
        var session = new TotalSourceCallSession(compilation, null, null, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            session.MayBeCaptured(compilation.GetSemanticModel(tree).GetDeclaredSymbol(designation)!, call, static () => { }),
            Is.True
        );
    }

    private static async Task<(CSharpCompilation Compilation, IMethodSymbol Owner)> SubjectAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "ClosureCaptureInventory",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        return (compilation, (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(method)!);
    }
}
