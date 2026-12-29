using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousPrimaryConstructorTests
{
    [TestCase("public class C(object value) { public System.Func<object> Target() => () => value; }")]
    [TestCase("public class C(int value) { public System.Func<int> Target() => () => { value++; return value; }; }")]
    [TestCase("public class C<T>(T value) { public System.Func<T> Target() => () => value; }")]
    [TestCase(
        "public class C(int value) { public System.Func<System.Threading.Tasks.Task<int>> Target() => async () => { await System.Threading.Tasks.Task.Yield(); return value; }; }"
    )]
    [TestCase("public class C(int value) { static void Bump(ref int x) { x++; } public System.Action Target() => () => Bump(ref value); }")]
    [TestCase(
        "public struct Counter { public int Value; public void Bump() { Value++; } } public class C(Counter value) { public System.Action Target() => () => value.Bump(); }"
    )]
    [TestCase("public class C(object value) { public System.Func<object> Target(object local) => () => local ?? value; }")]
    [TestCase("public class C(int value) { public int Target() { System.Action action = () => value++; action(); return value; } }")]
    [TestCase(
        "public class C(int value) { public object Target() { object local = null; System.Action a = () => { value++; local = null; }; a(); return local; } }"
    )]
    [TestCase("public record C(int value) { public System.Func<int> Target() => () => value; }")]
    public async Task PrimaryConstructorStorageIsAReceiverCapture(string source)
    {
        var (compilation, model, method, creation) = await SubjectAsync(source);

        CompilationAssert.NoErrors(compilation);
        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken), Is.EqualTo(source.Contains("local = null", StringComparison.Ordinal) ? null : (bool?)true));

        var target = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
        var context = new TotalLoweringContext(new IrFactory(), target);
        context.ModelReceiver();
        var graph = ControlFlowGraph.Create(method, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task PrimaryConstructorParameterInExpressionTreeLowers()
    {
        const string source =
            "public class C(int value) { public System.Linq.Expressions.Expression<System.Func<int>> Target() => () => value; }";
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "PrimaryExpressionTree",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var conversion = model.GetOperation(method, token)!.Descendants().OfType<IConversionOperation>().Single();

        Assert.That(AnonymousFunctionCreation.Captures(conversion, compilation, token), Is.True);

        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task NameOfPrimaryParameterDoesNotCaptureTheReceiver()
    {
        const string source = "public class C(int value) { public System.Func<string> Target() => () => nameof(value); }";
        var (compilation, _, _, creation) = await SubjectAsync(source);

        CompilationAssert.NoErrors(compilation);
        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    [TestCase(
        "public class C(int value) { public string Target() { string local = \"a\"; System.Action a = () => { value++; local = \"b\"; }; a(); return local; } }"
    )]
    [TestCase(
        "public class C(int value) { public object Target() { object local = null; System.Func<System.Threading.Tasks.Task> a = async () => { await System.Threading.Tasks.Task.Yield(); value++; local = null; }; System.GC.KeepAlive(a); return local; } }"
    )]
    public async Task OwnedMutableCapturesAndAForeignCaptureOfAPrimaryParameterRemainUnsupported(string source)
    {
        var (compilation, model, method, _) = await SubjectAsync(source);

        CompilationAssert.NoErrors(compilation);

        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("public class C(int value) { public static System.Func<int> Target() => () => value; }")]
    [TestCase("public struct C(int value) { public System.Func<int> Target() => () => value; }")]
    [TestCase("public class C(int value) { public class Nested { public System.Func<int> Target() => () => value; } }")]
    [TestCase("public class C(in int value) { public System.Func<int> Target() => () => value; }")]
    public async Task InvalidStaticStructAndForeignCapturesRemainUnsupported(string source)
    {
        var (compilation, _, _, creation) = await SubjectAsync(source);

        Assert.That(compilation.GetDiagnostics().Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.True);
        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    private static async Task<(
        CSharpCompilation Compilation,
        SemanticModel Model,
        MethodDeclarationSyntax Method,
        IDelegateCreationOperation Creation
    )> SubjectAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "PrimaryConstructorCapture",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var operation = model.GetOperation(method)!;
        var creation = operation.Descendants().OfType<IDelegateCreationOperation>().Single();
        return (compilation, model, method, creation);
    }
}
