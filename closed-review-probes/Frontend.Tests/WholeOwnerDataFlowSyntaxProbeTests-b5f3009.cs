using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class WholeOwnerDataFlowSyntaxProbeTests
{
    [TestCase("public class C { public C(int n) { System.Action a = () => System.GC.KeepAlive(n); } }", "constructor", "n")]
    [TestCase("public class C { public C(int n) => Sink(() => System.GC.KeepAlive(n)); static void Sink(System.Action a) { } }", "constructor", "n")]
    [TestCase("public class C { public System.Action P { get { int n = 1; return () => System.GC.KeepAlive(n); } } }", "getter", "n")]
    [TestCase("public class C { public int P { set { System.Action a = () => System.GC.KeepAlive(value); } } }", "setter", "value")]
    [TestCase("public class C { public System.Action this[int n] => () => System.GC.KeepAlive(n); }", "indexer", "n")]
    [TestCase("public class C { public System.Action this[int n] { get => () => System.GC.KeepAlive(n); } }", "indexer", "n")]
    [TestCase("public class C { public static C operator +(C c, int n) { System.Action a = () => System.GC.KeepAlive(n); return c; } }", "operator", "n")]
    [TestCase("public class C { public static implicit operator int(C c) { System.Action a = () => System.GC.KeepAlive(c); return 0; } }", "conversion", "c")]
    [TestCase("public interface I { System.Action M(int n); } public class C : I { System.Action I.M(int n) => () => System.GC.KeepAlive(n); }", "explicit", "n")]
    public void WholeOwnerFlowReportsCapturedOwnerVariables(string source, string kind, string expected)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create("ClosureOwnerSyntax", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        IMethodSymbol owner = kind switch
        {
            "constructor" => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single())!,
            "getter" => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<AccessorDeclarationSyntax>().Single())!,
            "setter" => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<AccessorDeclarationSyntax>().Single())!,
            "indexer" => ((IPropertySymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<IndexerDeclarationSyntax>().Single())!).GetMethod!,
            "operator" => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<OperatorDeclarationSyntax>().Single())!,
            "conversion" => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<ConversionOperatorDeclarationSyntax>().Single())!,
            _ => (IMethodSymbol)model.GetDeclaredSymbol(root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static method => method.ExplicitInterfaceSpecifier != null))!
        };
        Assert.That(owner.DeclaringSyntaxReferences, Has.Length.EqualTo(1));
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax();
        var region = declaration switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            ConstructorDeclarationSyntax constructor => (SyntaxNode?)constructor.Body ?? constructor.ExpressionBody?.Expression,
            OperatorDeclarationSyntax op => (SyntaxNode?)op.Body ?? op.ExpressionBody?.Expression,
            ConversionOperatorDeclarationSyntax conversion => (SyntaxNode?)conversion.Body ?? conversion.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            IndexerDeclarationSyntax indexer => indexer.ExpressionBody?.Expression,
            PropertyDeclarationSyntax property => property.ExpressionBody?.Expression,
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        Assert.That(region, Is.Not.Null, declaration.Kind().ToString());
        var flow = region is StatementSyntax statement ? model.AnalyzeDataFlow(statement) : model.AnalyzeDataFlow((ExpressionSyntax)region!);
        Assert.That(flow, Is.Not.Null);
        Assert.That(flow!.Succeeded, Is.True);
        var captured = flow.CapturedInside.Where(symbol => symbol is ILocalSymbol or IParameterSymbol { IsThis: false } &&
            SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, owner));
        Assert.That(string.Join(",", captured.Select(static symbol => symbol.Name).Order(StringComparer.Ordinal)), Is.EqualTo(expected), declaration.Kind().ToString());
    }
}
