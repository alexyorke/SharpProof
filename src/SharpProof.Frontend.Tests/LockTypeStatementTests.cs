using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LockTypeStatementTests
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> ReferencePack = new(static () =>
    {
        var directory = Directory
            .GetDirectories(DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref", "9.*")
            .Order(StringComparer.Ordinal)
            .Last();
        return
        [
            .. Directory
                .GetFiles(Path.Combine(directory, "ref", "net9.0"), "*.dll")
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];
    });

    [TestCase("int Target(System.Threading.Lock gate, int x) { lock (gate) { return x + 1; } }")]
    [TestCase("int Target(System.Threading.Lock gate, int x) { lock (gate) { if (x > 0) return x; } return 0; }")]
    [TestCase("int Target(System.Threading.Lock gate, int x) { var y = x; lock (gate) { y = y + 1; } return y; }")]
    [TestCase("int Target(System.Threading.Lock? gate, int x) { lock (gate!) { return x; } }")]
    [TestCase("int Target(System.Threading.Lock gate, int x) { lock (gate) { static int F(int v) => v + 1; return F(x); } }")]
    [TestCase("int Target(System.Threading.Lock gate, int x) { int F() => x + 1; lock (gate) { return F(); } }")]
    public async Task ALockOnALockLowers(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, graph, context) = await CreateAsync(member);
        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(context, TestContext.CurrentContext.CancellationToken, session).Lower(graph);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task ACalleesLockOnALockLowers()
    {
        var (compilation, graph, context) = await CreateAsync(
            "int Target(Box box, System.Threading.Lock gate, int x) { return box.Run(gate, x); } "
                + "public sealed class Box { public int Run(System.Threading.Lock gate, int x) { lock (gate) { return x + 1; } } }"
        );
        var method = (await compilation.SyntaxTrees.Single().GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Run");
        var callee = CompilationModelProvider.GetCalleeGraph(compilation, method, TestContext.CurrentContext.CancellationToken)!;

        Assert.That(
            CompilationModelProvider.GetCalleeGraph(compilation, method, TestContext.CurrentContext.CancellationToken),
            Is.SameAs(callee)
        );
        Assert.That(
            callee.Blocks.SelectMany(static block => block.Operations).Select(static operation => operation.Kind),
            Has.None.EqualTo(OperationKind.ExpressionStatement)
        );

        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(context, TestContext.CurrentContext.CancellationToken, session).Lower(graph);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(System.Threading.Lock gate, int x) { lock (gate) { return x; } }", false)]
    [TestCase("int Target(object gate, int x) { lock (gate) { return x; } }", true)]
    [TestCase("int Target(System.Threading.Lock gate, int x) { return x; }", true)]
    public async Task OnlyALockOnALockChangesTheModel(string member, bool same)
    {
        ArgumentNullException.ThrowIfNull(member);

        var compilation = Compile(member);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = CompilationModelProvider.GetSemanticModel(compilation, tree);
        var (support, chosen) = CompilationModelProvider.GetGraphModel(model, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(support, Is.EqualTo(CompilerSupport.Supported));
        Assert.That(chosen, Is.Not.Null);
        Assert.That(ReferenceEquals(chosen, model), Is.EqualTo(same));
        Assert.That(
            CompilationModelProvider.GetGraphModel(model, declaration, TestContext.CurrentContext.CancellationToken).Model,
            Is.SameAs(chosen)
        );
    }

    private static CSharpCompilation Compile(string member)
    {
        var tree = CSharpSyntaxTree.ParseText(
            FrontendTestHelpers.WrapSubjectMembers("public static " + member),
            new CSharpParseOptions(LanguageVersion.Preview),
            "lock-type.cs"
        );
        var compilation = CSharpCompilation.Create(
            "LockType",
            [tree],
            ReferencePack.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }

    private static async Task<(
        CSharpCompilation Compilation,
        Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph Graph,
        TotalLoweringContext Context
    )> CreateAsync(string member)
    {
        var compilation = Compile(member);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First(static method => method.Identifier.ValueText == "Target");
        var model = CompilationModelProvider.GetSemanticModel(compilation, tree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(declaration, TestContext.CurrentContext.CancellationToken)!;
        return (
            compilation,
            SourceBodyGraphs.CreateGraph(declaration, method, model, TestContext.CurrentContext.CancellationToken)!,
            new TotalLoweringContext(new SharpProof.Ir.IrFactory(), method)
        );
    }
}
