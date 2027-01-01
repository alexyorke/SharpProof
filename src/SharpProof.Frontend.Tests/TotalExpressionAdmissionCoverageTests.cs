using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TotalExpressionAdmissionCoverageTests
{
    [TestCase("int[][]", true)]
    [TestCase("int[][]", false)]
    [TestCase("string[][][]", true)]
    [TestCase("string[][][]", false)]
    public void ConditionalClausesUseTheSelectedSequence(string type, bool useFirst)
    {
        ArgumentNullException.ThrowIfNull(type);
        using var subject = TypedProgramSubject.Create(
            $"bool Target(bool useFirst, {type} first, {type} backup) => (useFirst ? first : backup) == null;"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var expression = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single().ExpressionBody!.Expression;
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(expression)!;
        var lowered = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);
        Assert.That(lowered.Classification.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var variables = subject.Context.Parameters.Select(static binding => binding.Current).ToArray();
        var sequenceType = factory.GetVariableInfo(variables[1]).Type;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(variables[0], factory.CreateBooleanValue(useFirst))
            .Add(variables[1], factory.CreateSequenceValue(sequenceType, []))
            .Add(variables[2], factory.CreateNullValue(sequenceType));
        var interpreter = new IrInterpreter(factory);
        Assert.That(interpreter.Evaluate(lowered.SafeCondition, inputs).Value!.Boolean, Is.True);
        var first = type == "int[][]" ? (object)Array.Empty<int[]>() : Array.Empty<string[][]>();
        Assert.That(interpreter.Evaluate(lowered.Value, inputs).Value!.Boolean, Is.EqualTo(subject.Invoke([useFirst, first, null!])));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ConditionalSequenceGuardChecksOnlyTheSelectedReceiver(bool useFirst)
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(bool useFirst, int[][] first, Batch backup) => (useFirst ? first : backup.Rows) == null;",
            "public sealed class Batch { public int[][] Rows; }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var expression = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single().ExpressionBody!.Expression;
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(expression)!;
        var lowered = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);
        Assert.That(lowered.Classification.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var variables = subject.Context.Parameters.Select(static binding => binding.Current).ToArray();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(variables[0], factory.CreateBooleanValue(useFirst))
            .Add(variables[1], factory.CreateSequenceValue(factory.GetVariableInfo(variables[1]).Type, []))
            .Add(variables[2], factory.CreateNullValue(factory.GetVariableInfo(variables[2]).Type));
        var interpreter = new IrInterpreter(factory);
        Assert.That(interpreter.Evaluate(lowered.SafeCondition, inputs).Value!.Boolean, Is.EqualTo(useFirst));
        var runtime = subject.Invoke([useFirst, Array.Empty<int[]>(), null!]);
        Assert.That(runtime is NullReferenceException, Is.EqualTo(!useFirst));
    }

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
