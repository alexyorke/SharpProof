using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousFunctionLocalThisCaptureTests
{
    [TestCase("public int Target(int a) { int Add(int x) => x + _offset; System.Func<int, int> f = y => Add(y); return f(a); }")]
    [TestCase("public System.Func<int, int> Target() { int Add(int x) => x + _offset; return y => Add(y); }")]
    [TestCase("public int Target(int a) { int Inner(int x) => x + _offset; int Outer(int x) => Inner(x); System.Func<int, int> f = y => Outer(y); return f(a); }")]
    [TestCase("public int Target(int a) { int Add(int x) => x + _offset + a; System.Func<int, int> f = y => Add(y); return f(a); }")]
    [TestCase("public int Target(int a) { int Add(int x) => Helper(x); System.Func<int, int> f = y => Add(y); return f(a); }")]
    public async Task LambdaCallingLocalFunctionCapturingThisLowers(string member)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, model, method, creation) = await CompileAsync(member, token);

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.True);

        var target = (IMethodSymbol)model.GetDeclaredSymbol(method, token)!;
        var context = new TotalLoweringContext(new IrFactory(), target) { Compilation = compilation };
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
    public async Task LocalFunctionGroupCallingSiblingCapturingThisLowers()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = """
            public int Target(int a)
            {
                int Inner(int x) => x + _offset;
                int Outer(int x) => Inner(x);
                System.Func<int, int> f = Outer;
                return f(a);
            }
            """;
        var (compilation, model, method, creation) = await CompileAsync(member, token);
        var target = (IMethodSymbol)model.GetDeclaredSymbol(method, token)!;

        Assert.That(AnonymousFunctionCreation.LocalFunctionGroupCaptures(creation, target, compilation, static () => { }, token), Is.True);

        var context = new TotalLoweringContext(new IrFactory(), target) { Compilation = compilation };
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
    public async Task ConstructorLambdaCallingLocalFunctionCapturingThisStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = "public C() { int Read() => _offset; System.Func<int> f = () => Read(); System.GC.KeepAlive(f); }";
        var (compilation, _, _, creation) = await CompileAsync(member, token, isConstructor: true);

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.Null);
    }

    [Test]
    public async Task NestedCallbackInsideCalledLocalFunctionReadingThisStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = """
            public int Target(int a)
            {
                int Outer(int x) { System.Func<int> inner = () => _offset + x; return inner(); }
                System.Func<int, int> f = y => Outer(y);
                return f(a);
            }
            """;
        var (compilation, _, _, creation) = await CompileAsync(member, token);

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.Null);
    }

    [Test]
    public async Task LambdaCallingLocalFunctionThatMutatesCapturedLocalAndReadsThisStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = """
            public int Target(int a)
            {
                int count = a;
                int Bump() { count++; return _offset; }
                System.Func<int> f = () => Bump();
                return f() + count;
            }
            """;
        var (compilation, _, _, creation) = await CompileAsync(member, token);

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.Null);
    }

    [Test]
    public async Task IndependentCollectLocalFunctionCapturesStillRejectsThis()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = "public int Target() { int Read() => _offset; System.Func<int> f = () => Read(); return f(); }";
        var (compilation, model, method, _) = await CompileAsync(member, token);
        var local = method.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var localSymbol = (IMethodSymbol)model.GetDeclaredSymbol(local, token)!;
        var remaining = AnonymousFunctionCreation.MaximumWork;

        Assert.That(AnonymousFunctionCreation.CollectLocalFunctionCaptures(localSymbol, compilation, ref remaining, token), Is.False);
    }

    [Test]
    public async Task MutatingLocalFunctionCalledThroughLambdaIsMarkedCapturingAndAllocates()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string member = """
            public int Target(int x)
            {
                void Set() => _offset = 99;
                System.Action f = () => Set();
                _offset = x;
                f();
                return _offset;
            }
            """;
        var (compilation, model, method, creation) = await CompileAsync(member, token);

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.True);

        var target = (IMethodSymbol)model.GetDeclaredSymbol(method, token)!;
        var context = new TotalLoweringContext(new IrFactory(), target) { Compilation = compilation };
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
        var calls = lowered.Program.Blocks.SelectMany(static b => b.Instructions).OfType<IrCallInstruction>().ToList();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(
            calls.Any(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation) == IrOpaqueCallEffects.All),
            Is.True
        );
    }

    private static async Task<(
        CSharpCompilation Compilation,
        SemanticModel Model,
        BaseMethodDeclarationSyntax Method,
        IDelegateCreationOperation Creation
    )> CompileAsync(string member, CancellationToken token, bool isConstructor = false)
    {
        var source = "public sealed class C { private int _offset; private int Helper(int x) => x + _offset; " + member + " }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "AnonymousLocalThisCapture",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(token);
        BaseMethodDeclarationSyntax method = isConstructor
            ? root.DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single()
            : root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static m => m.Identifier.ValueText == "Target");
        var creation = model.GetOperation(method, token)!.DescendantsAndSelf().OfType<IDelegateCreationOperation>().First();
        return (compilation, model, method, creation);
    }
}
