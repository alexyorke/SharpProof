using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TotalExpressionAdmissionCoverageTests
{
    [TestCase("bool Target(int x) => x is int and >= 0;")]
    [TestCase("bool Target(int x) => x is >= 0 and int;")]
    [TestCase("bool Target(int x) => x is int or < 0;")]
    [TestCase("bool Target(int x) => x is < 0 or int;")]
    public async Task CombinedTypePatternsReplayInBodiesWhileClausesStayClosed(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var subject = TypedProgramSubject.Create(source);

        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<IsPatternExpressionSyntax>()
            .Single();
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var expression = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(expression.Classification.IsExact, Is.False);
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var input in new[] { -1, 0, 1 })
        {
            var replay = subject.Execute(lowered, [input]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([input])));
        }
    }

    [Test]
    public async Task DeepValidExpressionPreservesTheProductionDepthBoundary()
    {
        var expressionText = string.Concat(Enumerable.Repeat("x + (", 270)) + "x" + new string(')', 270);
        using var subject = TypedProgramSubject.Create("int Target(int x) => " + expressionText + ";");

        Assert.That(subject.Invoke([1]), Is.EqualTo(271));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single()
            .ExpressionBody!.Expression;
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var result = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(result.Classification.Abstention, Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
    }

    [TestCase("string Target(string text) => (string)null + (string)null;", "")]
    [TestCase("string Target(string text) => text + \"\";", "proof")]
    public void DegenerateConcatenationRetainsItsCompiledValue(string members, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke(["proof"]), Is.EqualTo(expected));

        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
