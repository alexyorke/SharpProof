using System.Collections.Immutable;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class StringConcatEvaluationIdentityTests
{
    [Test]
    public async Task DistinctConcatEvaluationsDoNotProveReferenceEqual()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var first = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var second = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var outcome = await VerifyAsync(
            factory,
            [
                Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(a), factory.String("x"))),
                Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String("y"))),
            ],
            factory.Binary(IrBinaryOperator.Equal, first, second),
            [a, b]
        );

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task DistinctConcatEvaluationInequalityAssumptionDoesNotProveContradiction()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var first = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var second = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var outcome = await VerifyAsync(
            factory,
            [Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, first, second))],
            factory.Boolean(false),
            [a, b]
        );

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ConditionalWrappingDistinctConcatEvaluationsDoesNotProveEqual()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var first = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var second = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var left = factory.Conditional(factory.Variable(flag), first, factory.Variable(a));
        var right = factory.Conditional(factory.Variable(flag), second, factory.Variable(a));
        var outcome = await VerifyAsync(
            factory,
            [
                Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(a), factory.String("x"))),
                Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String("y"))),
            ],
            factory.Binary(IrBinaryOperator.Equal, left, right),
            [flag, a, b]
        );

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ConcatEvaluationDoesNotProveEqualToPlainConcatOrLiteral()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var evaluated = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var plain = factory.Binary(IrBinaryOperator.StringConcat, factory.Variable(a), factory.Variable(b));
        ImmutableArray<Assumption> assumptions =
        [
            Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(a), factory.String("x"))),
            Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String("y"))),
        ];

        var vsPlain = await VerifyAsync(factory, assumptions, factory.Binary(IrBinaryOperator.Equal, evaluated, plain), [a, b]);
        var vsLiteral = await VerifyAsync(
            factory,
            assumptions,
            factory.Binary(IrBinaryOperator.Equal, evaluated, factory.String("xy")),
            [a, b]
        );

        Assert.That(vsPlain, Is.Not.TypeOf<ProvenOutcome>(), vsPlain.ToString());
        Assert.That(vsLiteral, Is.Not.TypeOf<ProvenOutcome>(), vsLiteral.ToString());
    }

    [Test]
    public async Task SameConcatEvaluationStaysReflexiveAndPreservesTextLengthAndNullness()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var first = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var second = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var reflexive = factory.Binary(IrBinaryOperator.Equal, first, first);
        var sameText = factory.Binary(IrBinaryOperator.StringEquals, first, second);
        var sameLength = factory.Binary(IrBinaryOperator.Equal, factory.Length(first), factory.Length(second));
        var nonNull = factory.Binary(IrBinaryOperator.NotEqual, first, factory.Null(factory.StringType));
        var claim = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.AndAlso, reflexive, sameText),
            factory.Binary(IrBinaryOperator.AndAlso, sameLength, nonNull)
        );
        var outcome = await VerifyAsync(factory, [], claim, [a, b]);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ConcatEvaluationWithEmptyOperandPreservesAliasingAndMatchesObjectCast()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var v = factory.CreateVariable("v", factory.StringType);
        var evaluated = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var emptyAlias = await VerifyAsync(
            factory,
            [
                Assume(factory, factory.Binary(IrBinaryOperator.GreaterThan, factory.Length(factory.Variable(a)), factory.Integer(0))),
                Assume(factory, factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String(""))),
            ],
            factory.Binary(IrBinaryOperator.Equal, evaluated, factory.Variable(a)),
            [a, b]
        );
        var castConsistency = await VerifyAsync(
            factory,
            [Assume(factory, factory.Binary(IrBinaryOperator.Equal, factory.Variable(v), evaluated))],
            factory.Binary(
                IrBinaryOperator.Equal,
                factory.Cast(factory.ObjectType, factory.Variable(v)),
                factory.Cast(factory.ObjectType, evaluated)
            ),
            [a, b, v]
        );

        Assert.That(emptyAlias, Is.TypeOf<ProvenOutcome>(), emptyAlias.ToString());
        Assert.That(castConsistency, Is.TypeOf<ProvenOutcome>(), castConsistency.ToString());
    }

    [Test]
    public async Task SharedConditionalBranchesWithoutAllocationsPreserveEquality()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var inner = factory.Conditional(factory.Variable(flag), factory.Variable(a), factory.Variable(b));
        var outer = factory.Conditional(factory.Variable(flag), inner, inner);
        var outcome = await VerifyAsync(
            factory,
            [Assume(factory, factory.Binary(IrBinaryOperator.Equal, factory.Variable(a), factory.Variable(b)))],
            factory.Binary(IrBinaryOperator.Equal, outer, factory.Variable(a)),
            [flag, a, b]
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task DistinctEmptyArraySingletonsAreNotEqual()
    {
        var factory = new IrFactory();
        var objects = factory.EmptyArray(factory.GetOrCreateSequenceType(factory.ObjectType));
        var strings = factory.EmptyArray(factory.GetOrCreateSequenceType(factory.StringType));
        var outcome = await VerifyAsync(
            factory,
            [],
            factory.Binary(
                IrBinaryOperator.NotEqual,
                factory.Cast(factory.ObjectType, objects),
                factory.Cast(factory.ObjectType, strings)),
            []
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task SameTypeEmptyArraysStayEqual()
    {
        var factory = new IrFactory();
        var first = factory.EmptyArray(factory.GetOrCreateSequenceType(factory.IntegerType));
        var second = factory.EmptyArray(factory.GetOrCreateSequenceType(factory.IntegerType));
        var outcome = await VerifyAsync(
            factory,
            [],
            factory.Binary(IrBinaryOperator.Equal, first, second),
            []
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    private static Assumption Assume(IrFactory factory, IrTerm predicate)
    {
        return new(factory, predicate, new LoweredJustification(factory.CreateOperation()));
    }

    private static async Task<ProofOutcome> VerifyAsync(
        IrFactory factory,
        ImmutableArray<Assumption> assumptions,
        IrTerm goal,
        ImmutableArray<SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>> variables
    )
    {
        var query = new VerificationQuery(
            factory,
            assumptions,
            new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            variables
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        return await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
    }
}
