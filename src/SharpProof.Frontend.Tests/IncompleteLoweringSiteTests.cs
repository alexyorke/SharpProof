using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A lowering that gives up as a whole abstains at one operation with no source. Its description says where it gave up, so a census
// can tell the places apart instead of counting them all as one control-flow blocker.
[TestFixture]
public sealed class IncompleteLoweringSiteTests
{
    [Test]
    public async Task ALoweringThatGivesUpNamesWhereItGaveUp()
    {
        var source = FrontendTestHelpers.WrapSubjectMembers("public static int Target(int x) { try { throw; } finally { x++; } }");
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "incomplete-site.cs");
        var compilation = CSharpCompilation.Create(
            "IncompleteSite",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "Target");
        var graph = ControlFlowGraph.Create(method, model)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context);

        Assert.That(lowering.IsExact, Is.False);

        var abstention = lowering.Abstentions.Single();

        Assert.That(abstention.Reason, Is.EqualTo(FrontendAbstention.UnsupportedControlFlow));
        // The member that threw.
        Assert.That(IrOperationSites.IncompleteSite(factory, abstention.Operation), Does.Match("^[A-Za-z_][A-Za-z0-9_]*$"));
    }
}
