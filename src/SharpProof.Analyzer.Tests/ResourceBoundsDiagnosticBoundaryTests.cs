using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.Analyzer;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class ResourceBoundsDiagnosticBoundaryTests
{
    [Test]
    public void DisabledResourceRuleDoesNotRegisterMethodCallbacks()
    {
        var compilation = AnalyzerTestHost.CreateCompilation("class C { void M() {} }", []);
        var registration = new ResourceRegistration(compilation, new AnalyzerOptions([]), TestContext.CurrentContext.CancellationToken);
        ResourceBoundsDiagnostics.Register(registration);

        Assert.That(registration.MethodAction, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PublicSdkContextAdmissionRequiresADeclaredMethod(bool speculative)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = AnalyzerTestHost.CreateCompilation(
            "public static class C { public static void Target(int n) { var value=new int[n]; } }",
            ["SP0060"]
        );
        var tree = compilation.SyntaxTrees.Single();
        var original = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var originalModel = compilation.GetSemanticModel(tree);
        var symbol = originalModel.GetDeclaredSymbol(original, token);

        Assert.That(symbol, Is.Not.Null);

        var declaration = original;
        SemanticModel model = originalModel;
        if (speculative)
        {
            declaration = original.WithBody((BlockSyntax)SyntaxFactory.ParseStatement("{ var replacement=new int[n]; }"));
            Assert.That(
                originalModel.TryGetSpeculativeSemanticModelForMethodBody(
                    original.Body!.Statements[0].SpanStart,
                    declaration,
                    out var replacementModel
                ),
                Is.True
            );
            model = replacementModel!;
        }

        Assert.That(model.IsSpeculativeSemanticModel, Is.EqualTo(speculative));
        Assert.That(model.Compilation, Is.SameAs(compilation));
        Assert.That(compilation.ContainsSyntaxTree(model.SyntaxTree), Is.EqualTo(!speculative));
        Assert.That(model.GetDeclaredSymbol(declaration, token), speculative ? Is.Null : Is.SameAs(symbol));
        Assert.That(model.GetOperation(declaration.Body!, token), Is.Not.Null);

        var options = new AnalyzerOptions([]);
        var registration = new ResourceRegistration(compilation, options, token);
        ResourceBoundsDiagnostics.Register(registration);
        var reports = new List<Diagnostic>();
        var context = new SyntaxNodeAnalysisContext(
            declaration,
            symbol,
            model,
            options,
            reports.Add,
            static diagnostic => diagnostic.Id == "SP0060",
            token
        );

        Assert.That(registration.MethodAction, Is.Not.Null);
        registration.MethodAction!(context);
        if (speculative)
        {
            Assert.That(reports, Is.Empty);
        }
        else
        {
            Assert.That(reports, Has.Count.EqualTo(1));
            Assert.That(reports[0].Id, Is.EqualTo("SP0060"));
            Assert.That(reports[0].Properties["ResourceStatus"], Is.EqualTo("Proven"));
            Assert.That(reports[0].Properties["ArrayAllocationsUpperBound"], Is.EqualTo("1"));
            Assert.That(reports[0].Properties["AllocatedElementsUpperBound"], Is.EqualTo("max(0, n)"));
        }
    }

    [TestCase("public sealed class C { public C(int n) { var a = new int[n]; for (var i = 0; i < n; i++) { } } }", "max(0, n)")]
    [TestCase("public sealed class C { public int P { get { var a = new int[3]; return a.Length; } } }", "0")]
    [TestCase("public sealed class C { public static C operator +(C a, C b) { var x = new int[2]; return a; } }", "0")]
    [TestCase("public sealed class C { public static implicit operator C(int n) { var a = new int[n]; return new C(); } }", "0")]
    [TestCase("public sealed class C { ~C() { var a = new int[2]; } }", "0")]
    public async Task NonMethodDeclarationsReceiveProvenResourceBounds(string source, string loops)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(loops);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0060"]);

        AnalyzerTestHost.AssertIds(diagnostics, "SP0060", 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics[0].Properties["ResourceStatus"], Is.EqualTo("Proven"));
            Assert.That(diagnostics[0].Properties["LoopIterationsUpperBound"], Is.EqualTo(loops));
            Assert.That(diagnostics[0].Properties["ArrayAllocationsUpperBound"], Is.EqualTo("1"));
        }
    }

    [Test]
    public async Task LocalFunctionReceivesItsOwnResourceBoundsDiagnostic()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "public sealed class C { public static void M(int n) { void Local(int m) { var a = new int[m]; } Local(n); } }",
            null, ["SP0060"]);

        Assert.That(diagnostics.Length, Is.EqualTo(2));
        Assert.That(diagnostics.Select(static d => d.Properties["ResourceStatus"]), Is.EquivalentTo(new[] { "Unknown", "Proven" }));
        Assert.That(diagnostics.Single(static d => d.Properties["ResourceStatus"] == "Proven").Properties["ArrayAllocationsUpperBound"], Is.EqualTo("1"));
    }

    [Test]
    public async Task GeneratedConstructorReceivesNoResourceBoundsDiagnostic()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            // <auto-generated />
            public sealed class C { public C(int n) { var a = new int[n]; } }
            """,
            null, ["SP0060"], filePath: "C.g.cs");

        Assert.That(diagnostics, Is.Empty);
    }

    private sealed class ResourceRegistration(Compilation compilation, AnalyzerOptions options, CancellationToken token)
        : CompilationStartAnalysisContext(
            compilation ?? throw new ArgumentNullException(nameof(compilation)),
            options ?? throw new ArgumentNullException(nameof(options)),
            token
        )
    {
        internal Action<SyntaxNodeAnalysisContext>? MethodAction { get; private set; }

        public override void RegisterSyntaxNodeAction<TLanguageKindEnum>(
            Action<SyntaxNodeAnalysisContext> action,
            ImmutableArray<TLanguageKindEnum> syntaxKinds
        )
        {
            ArgumentNullException.ThrowIfNull(action);
            Assert.That(syntaxKinds.IsDefault, Is.False);
            Assert.That(syntaxKinds.Cast<object>(), Is.EqualTo(new object[]
            {
                SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.GetAccessorDeclaration,
                SyntaxKind.SetAccessorDeclaration, SyntaxKind.AddAccessorDeclaration, SyntaxKind.RemoveAccessorDeclaration,
                SyntaxKind.OperatorDeclaration, SyntaxKind.ConversionOperatorDeclaration, SyntaxKind.DestructorDeclaration,
                SyntaxKind.LocalFunctionStatement
            }));
            MethodAction = action;
        }

        public override void RegisterCompilationEndAction(Action<CompilationAnalysisContext> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }

        public override void RegisterSemanticModelAction(Action<SemanticModelAnalysisContext> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }

        public override void RegisterSymbolAction(Action<SymbolAnalysisContext> action, ImmutableArray<SymbolKind> symbolKinds)
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }

        public override void RegisterCodeBlockStartAction<TLanguageKindEnum>(
            Action<CodeBlockStartAnalysisContext<TLanguageKindEnum>> action
        )
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }

        public override void RegisterCodeBlockAction(Action<CodeBlockAnalysisContext> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }

        public override void RegisterSyntaxTreeAction(Action<SyntaxTreeAnalysisContext> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            throw new InvalidOperationException("Only the resource syntax-node action is expected.");
        }
    }
}
