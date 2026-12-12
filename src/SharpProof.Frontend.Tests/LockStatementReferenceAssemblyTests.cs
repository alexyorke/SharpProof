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
        return [.. Directory.GetFiles(Path.Combine(directory, "ref", "net8.0"), "*.dll")
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))];
    });

    [TestCase("int Target(object gate, int x) { lock (gate) { return x + 1; } }")]
    [TestCase("int Target(object gate, int x) { lock (gate) { if (x > 0) return x; } return 0; }")]
    [TestCase("int Target(object gate, int x) { var y = x; lock (gate) { y = y + 1; } return y; }")]
    public void LockStatementLowersAgainstReferenceAssemblies(string member)
    {
        var graphAndContext = Create(member, ReferencePack.Value);
        var lowering = RoslynProgramLowering.LowerCandidate(graphAndContext.Graph, graphAndContext.Context);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A callee's lock statement is found through the reference assemblies only as the lowering admits
    // it: a retry that refuses the expansions the audit's first gaps admitted leaves it an unknown call.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ACalleesLockStatementBindsUnlessTheRetryRefusesIt(bool refuse, bool bound)
    {
        const string member = "int Target(Box box, object gate, int x) { return box.Run(gate, x); } " +
            "public sealed class Box { public int Run(object gate, int x) { lock (gate) { return x + 1; } } }";
        var graphAndContext = Create(member, ReferencePack.Value);
        var session = TotalSourceCallSession.CreatePrepared(graphAndContext.Graph.OriginalOperation.SemanticModel!.Compilation,
            static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true, refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(graphAndContext.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(graphAndContext.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(session.CalleeExtensionBound, Is.EqualTo(bound));
    }

    // Callees whose lock statements bind can together need more work than the body has, which they did not
    // when each was an unknown call. Lowering again without them gives back the exact lowering.
    [Test]
    public void ARetryRecoversABodyWhoseCalleesLocksExhaustedTheWork()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 150));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(gate, x)", 40));
        var member = "int Target(Box box, object gate, int x) { return " + calls + "; } " +
            "public sealed class Box { public int Run(object gate, int x) { lock (gate) { " + statements + "return x; } } }";
        var graphAndContext = Create(member, ReferencePack.Value);
        var session = TotalSourceCallSession.CreatePrepared(graphAndContext.Graph.OriginalOperation.SemanticModel!.Compilation,
            static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        var first = new RoslynTotalProgramLowerer(graphAndContext.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(graphAndContext.Graph);
        Assert.That(first.IsExact, Is.False, "the callees' expansions exceed the work");
        Assert.That(first.ConstructionLimitExceeded, Is.True);
        Assert.That(session.BoundExtensions & CalleeExtension.Lock, Is.EqualTo(CalleeExtension.Lock));

        var retried = Create(member, ReferencePack.Value);
        var lowering = RoslynProgramLowering.LowerCandidate(retried.Graph, retried.Context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void TheMonitorIsFoundInAnAssemblyApartFromObject()
    {
        // The case this guards against: object and Monitor come from different assemblies.
        var compilation = CSharpCompilation.Create("Check", [CSharpSyntaxTree.ParseText("class C { void M(object o) { lock (o) { } } }")],
            ReferencePack.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var monitor = compilation.GetTypeByMetadataName("System.Threading.Monitor")!;
        Assert.That(SymbolEqualityComparer.Default.Equals(monitor.ContainingAssembly, compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly), Is.False);
    }

    private static (ControlFlowGraph Graph, TotalLoweringContext Context) Create(string member, ImmutableArray<MetadataReference> references)
    {
        var tree = CSharpSyntaxTree.ParseText(FrontendTestHelpers.WrapSubjectMembers("public static " + member),
            new CSharpParseOptions(LanguageVersion.CSharp12), "lock-reference.cs");
        var compilation = CSharpCompilation.Create("LockReference", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        return (ControlFlowGraph.Create(method, model)!,
            new TotalLoweringContext(new SharpProof.Ir.IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!));
    }
}
