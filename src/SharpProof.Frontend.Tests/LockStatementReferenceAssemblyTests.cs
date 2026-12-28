using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A project compiled against reference assemblies finds Monitor in System.Threading, apart from the assembly that defines object.
// The lock statement must lower there as it does against the runtime's own assemblies.
[TestFixture]
public sealed class LockStatementReferenceAssemblyTests
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> ReferencePack = new(static () =>
    {
        var packs = "/usr/share/dotnet/packs/Microsoft.NETCore.App.Ref";
        var directory = Directory.GetDirectories(packs, "8.*").Order(StringComparer.Ordinal).Last();
        return
        [
            .. Directory
                .GetFiles(Path.Combine(directory, "ref", "net8.0"), "*.dll")
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];
    });

    [TestCase("int Target(object gate, int x) { lock (gate) { return x + 1; } }")]
    [TestCase("int Target(object gate, int x) { lock (gate) { if (x > 0) return x; } return 0; }")]
    [TestCase("int Target(object gate, int x) { var y = x; lock (gate) { y = y + 1; } return y; }")]
    public async Task LockStatementLowersAgainstReferenceAssemblies(string member)
    {
        var graphAndContext = await CreateAsync(member, ReferencePack.Value);
        var lowering = RoslynProgramLowering.LowerCandidate(graphAndContext.Graph, graphAndContext.Context);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A callee's lock statement is found through the reference assemblies.
    [Test]
    public async Task ACalleesLockStatementBinds()
    {
        const string member =
            "int Target(Box box, object gate, int x) { return box.Run(gate, x); } "
            + "public sealed class Box { public int Run(object gate, int x) { lock (gate) { return x + 1; } } }";
        var graphAndContext = await CreateAsync(member, ReferencePack.Value);
        var session = TotalSourceCallSession.CreatePrepared(
            graphAndContext.Graph.OriginalOperation.SemanticModel!.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(graphAndContext.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            graphAndContext.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Callees whose lock statements bind can together need more work than there
    // is: the rest then run as unknown calls.
    [Test]
    public async Task ABodyWhoseCalleesLocksExceedTheWorkStillLowers()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 150));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(gate, x)", 40));
        var member =
            "int Target(Box box, object gate, int x) { return "
            + calls
            + "; } "
            + "public sealed class Box { public int Run(object gate, int x) { lock (gate) { "
            + statements
            + "return x; } } }";
        var graphAndContext = await CreateAsync(member, ReferencePack.Value);
        var retried = await CreateAsync(member, ReferencePack.Value);
        var lowering = RoslynProgramLowering.LowerCandidate(
            retried.Graph,
            retried.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A source Monitor is not the framework's, so the flag the compiler declares
    // for it is an unexplained local.
    [Test]
    public async Task ALockOverASourceMonitorIsNotLowered()
    {
        const string monitor =
            "namespace System.Threading { public static class Monitor { "
            + "public static void Enter(object value, ref bool taken) { } public static void Exit(object value) { } } } ";
        var tree = CSharpSyntaxTree.ParseText(
            monitor + "public static class Subject { public static int Target(object gate, int x) { lock (gate) { return x; } } }",
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "SourceMonitor",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(
            new SharpProof.Ir.IrFactory(),
            (IMethodSymbol)model.GetDeclaredSymbol(method, TestContext.CurrentContext.CancellationToken)!
        );
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, TestContext.CurrentContext.CancellationToken)!,
            context
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void TheMonitorIsFoundInAnAssemblyApartFromObject()
    {
        // The case this guards against: object and Monitor come from different assemblies.
        var compilation = CSharpCompilation.Create(
            "Check",
            [CSharpSyntaxTree.ParseText("class C { void M(object o) { lock (o) { } } }")],
            ReferencePack.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var monitor = compilation.GetTypeByMetadataName("System.Threading.Monitor")!;

        Assert.That(
            SymbolEqualityComparer.Default.Equals(
                monitor.ContainingAssembly,
                compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly
            ),
            Is.False
        );
    }

    private static async Task<(ControlFlowGraph Graph, TotalLoweringContext Context)> CreateAsync(
        string member,
        ImmutableArray<MetadataReference> references
    )
    {
        var tree = CSharpSyntaxTree.ParseText(
            FrontendTestHelpers.WrapSubjectMembers("public static " + member),
            new CSharpParseOptions(LanguageVersion.CSharp12),
            "lock-reference.cs"
        );
        var compilation = CSharpCompilation.Create(
            "LockReference",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        return (
            ControlFlowGraph.Create(method, model)!,
            new TotalLoweringContext(new SharpProof.Ir.IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!)
        );
    }
}
