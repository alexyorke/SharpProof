using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A leading allocation in a lambda body runs the allocated type's implicit
// (beforefieldinit) initializer at the allocation itself, exactly as it does
// in a method body. The lambda census session admits no unknown initializer
// calls, so the session must admit the leading construction from its own
// leading/anonymous-root evidence.
[TestFixture]
public sealed class LambdaLeadingConstructionInitializerTests
{
    private const string ImplicitBuilderWidget = """
        public class W { private static readonly System.Text.StringBuilder S = new("x"); public int F => S.Length; }
        """;

    private const string ExplicitBuilderWidget = """
        public class W { private static readonly System.Text.StringBuilder S = new("x"); public W() { } public int F => S.Length; }
        """;

    private const string EffectfulWidget = """
        public class W { private static readonly int S = System.Console.Read(); public W() { } public int F => S; }
        """;

    private const string ExplicitStaticCtorWidget = """
        public class W { private static readonly int S; static W() { S = 1; } public W() { } public int F => S; }
        """;

    private const string FreshWidget = """
        public class W { private static readonly object S = new object(); public W() { } public object F => S; }
        """;

    [Test]
    public async Task M1_ImplicitConstructorLambdaLeadingAllocationLowersExactly()
    {
        var lowered = await LowerLambdaAsync(ImplicitBuilderWidget,
            "public class C { public System.Func<W> Target() => () => new W(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task M3_ExplicitConstructorLambdaLeadingAllocationLowersExactly()
    {
        var lowered = await LowerLambdaAsync(ExplicitBuilderWidget,
            "public class C { public System.Func<W> Target() => () => new W(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task M6_EffectfulInitializerLambdaLeadingAllocationLowersExactly()
    {
        var lowered = await LowerLambdaAsync(EffectfulWidget,
            "public class C { public System.Func<W> Target() => () => new W(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task N2_ExplicitStaticConstructorLambdaLeadingAllocationLowersExactly()
    {
        var lowered = await LowerLambdaAsync(ExplicitStaticCtorWidget,
            "public class C { public System.Func<W> Target() => () => new W(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task N3_NestedLambdaLeadingAllocationLowersExactly()
    {
        var lowered = await LowerLambdaAsync(EffectfulWidget,
            "public class C { public System.Func<System.Func<W>> Target() => () => () => new W(); }",
            lambdaIndex: 1);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task M2_FreshInitializerLambdaLeadingAllocationStaysExact()
    {
        var lowered = await LowerLambdaAsync(FreshWidget,
            "public class C { public System.Func<W> Target() => () => new W(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task N1_NonLeadingLambdaAllocationStaysRefused()
    {
        var lowered = await LowerLambdaAsync(EffectfulWidget,
            "public class C { public System.Func<W> Target() => () => { object box = new object(); System.GC.KeepAlive(box); return new W(); }; }");
        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task M5_MethodHostLeadingAllocationStaysExact()
    {
        using var subject = TypedProgramSubject.Create("W Target() => new W();", EffectfulWidget);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    private static async Task<FrontendProgramLoweringResult> LowerLambdaAsync(
        string widget, string host, int lambdaIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(host);
        var tree = CSharpSyntaxTree.ParseText(widget + "\n" + host, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "LambdaLeadingConstruction",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var model = compilation.GetSemanticModel(tree);
        Assert.That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty,
            string.Join("\n", compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())));
        var syntax = (await tree.GetRootAsync(Token))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .ElementAt(lambdaIndex);
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        return RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
    }
}
