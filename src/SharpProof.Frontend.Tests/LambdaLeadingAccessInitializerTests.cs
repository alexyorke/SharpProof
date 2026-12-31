using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A leading access in a lambda body runs the accessed type's implicit
// (beforefieldinit) initializer at the access itself, exactly as in a
// method body. The lambda census session admits no unknown initializer
// calls, so the session admits the leading gates for anonymous roots.
[TestFixture]
public sealed class LambdaLeadingAccessInitializerTests
{
    private const string EffectfulWidget = """
        public class W { public static int S = System.Console.Read(); public static int Touch() => S; public static int P => S; }
        """;

    [Test]
    public async Task LeadingFieldReadInLambdaLowersExactly()
    {
        var lowered = await LowerLambdaAsync(
            "public class C { public System.Func<int> Target() => () => W.S; }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task LeadingStaticCallInLambdaLowersExactly()
    {
        var lowered = await LowerLambdaAsync(
            "public class C { public System.Func<int> Target() => () => W.Touch(); }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task LeadingPropertyGetInLambdaLowersExactly()
    {
        var lowered = await LowerLambdaAsync(
            "public class C { public System.Func<int> Target() => () => W.P; }");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task NonLeadingFieldReadInLambdaStaysRefused()
    {
        var lowered = await LowerLambdaAsync(
            "public class C { public System.Func<int> Target() => () => { object b = new object(); System.GC.KeepAlive(b); return W.S; }; }");
        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void MethodHostLeadingFieldReadStaysExact()
    {
        using var subject = TypedProgramSubject.Create("int Target() => W.S;", EffectfulWidget);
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

    private static async Task<FrontendProgramLoweringResult> LowerLambdaAsync(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var tree = CSharpSyntaxTree.ParseText(EffectfulWidget + "\n" + host, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "LambdaLeadingAccess",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var model = compilation.GetSemanticModel(tree);
        Assert.That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty,
            string.Join("\n", compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())));
        var syntax = (await tree.GetRootAsync(Token))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        return RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
    }
}
