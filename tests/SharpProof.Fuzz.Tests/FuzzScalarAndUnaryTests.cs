using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Fuzz;
using SharpProof.Ir;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzScalarAndUnaryTests
{
    [Test]
    public void SemanticEdgesPreserveBooleanStringAndSharedSequenceInputs()
    {
        long[] shared = [4, 7];
        var cases = ImmutableArray.Create(
            new FrontendSemanticEdgeCase("bool", "bool value", "!value", [true], FrontendSubsetDecision.Exact, FrontendAbstention.None),
            new FrontendSemanticEdgeCase(
                "string",
                "string value",
                "value",
                ["proof"],
                FrontendSubsetDecision.Exact,
                FrontendAbstention.None
            ),
            new FrontendSemanticEdgeCase(
                "long[]",
                "long[] first, long[] second",
                "first",
                [shared, shared],
                FrontendSubsetDecision.Exact,
                FrontendAbstention.None
            )
        );

        var results = FrontendDifferentialOracle.CompareSemanticEdges(
            cases,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(results, Has.Length.EqualTo(cases.Length));
        for (var index = 0; index < results.Length; index++)
        {
            Assert.That(
                results[index].Status,
                Is.EqualTo(FuzzOracleStatus.Agreement),
                cases[index].Expression + ": " + results[index].Detail
            );
            Assert.That(results[index].ActualDecision, Is.EqualTo(cases[index].ExpectedDecision));
            Assert.That(results[index].ActualAbstention, Is.EqualTo(FrontendAbstention.None));
        }
    }

    [Test]
    public void IrUnaryCandidatesRetainTypeAndReduceNestedOperand()
    {
        var factory = new IrFactory();
        var variable = factory.Variable(factory.CreateVariable("value", factory.IntegerType));
        var parent = factory.Unary(IrUnaryOperator.Negate, factory.Binary(IrBinaryOperator.Add, variable, factory.Integer(2)));
        var candidates = IrStructuralShrinker.GetCandidates(factory, parent);

        Assert.That(candidates, Is.Not.Empty);
        Assert.That(candidates.Any(candidate => candidate is IrUnaryTerm), Is.True);
        foreach (var candidate in candidates)
        {
            Assert.That(candidate.Type, Is.EqualTo(parent.Type));
            Assert.That(IrStructuralShrinker.StructuralSize(candidate), Is.LessThan(IrStructuralShrinker.StructuralSize(parent)));
        }
    }

    [Test]
    public void FrontendUnaryAndConditionalCandidatesMatchCompiledEvaluation()
    {
        var integer = GeneratedCSharpExpression.Binary(
            GeneratedExpressionKind.Add,
            GeneratedCSharpExpression.Left(),
            GeneratedCSharpExpression.Integer(2)
        );
        var parents = ImmutableArray.Create(
            GeneratedCSharpExpression.Unary(GeneratedExpressionKind.Negate, integer),
            GeneratedCSharpExpression.Unary(
                GeneratedExpressionKind.Not,
                GeneratedCSharpExpression.Binary(
                    GeneratedExpressionKind.AndAlso,
                    GeneratedCSharpExpression.Condition(),
                    GeneratedCSharpExpression.Boolean(true)
                )
            ),
            GeneratedCSharpExpression.Conditional(GeneratedCSharpExpression.Condition(), integer, GeneratedCSharpExpression.Right())
        );
        var casesBuilder = ImmutableArray.CreateBuilder<GeneratedCSharpCase>();
        foreach (var parent in parents)
        {
            var candidates = CSharpStructuralShrinker.GetCandidates(parent);
            Assert.That(candidates, Is.Not.Empty);
            foreach (var candidate in candidates)
            {
                Assert.That(candidate.Type, Is.EqualTo(parent.Type));
                Assert.That(candidate.NodeCount, Is.LessThan(parent.NodeCount));
                casesBuilder.Add(new(candidate, 3, -1, true));
            }
        }

        var cases = casesBuilder.ToImmutable();
        var results = FrontendDifferentialOracle.CompareBatch(cases, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(results, Has.Length.EqualTo(cases.Length));
        for (var index = 0; index < results.Length; index++)
        {
            Assert.That(
                results[index].Status,
                Is.EqualTo(FuzzOracleStatus.Agreement),
                cases[index].Expression.Render() + ": " + results[index].Detail
            );
        }
    }
}
