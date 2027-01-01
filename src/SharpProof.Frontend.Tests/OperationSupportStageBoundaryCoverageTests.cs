using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OperationSupportStageBoundaryCoverageTests
{
    [Test]
    public async Task CompiledLiteralIsExactAtTheDepthBoundaryOnlyWithinTheBudget()
    {
        var tree = CSharpSyntaxTree.ParseText("public static class Subject { public static int Target() => 17; }");
        var compilation = CSharpCompilation.Create(
            "OperationStageBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var literal = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LiteralExpressionSyntax>()
            .Single();
        var operation = compilation.GetSemanticModel(tree).GetOperation(literal)!;

        Assert.That(operation.Kind, Is.EqualTo(OperationKind.Literal));
        var model = compilation.GetSemanticModel(tree);
        var method = (IMethodSymbol)model.GetEnclosingSymbol(literal.SpanStart)!;
        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var lowerer = new RoslynTotalExpressionLowerer(context);
        var value = lowerer.LowerClause(operation, depth: 255);
        Assert.That(value.Classification.IsExact, Is.True);
        Assert.That(((IrIntegerTerm)value.Value).Value, Is.EqualTo(17));
        Assert.That(lowerer.LowerClause(operation, depth: 256).Classification.Abstention,
            Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
    }
}
