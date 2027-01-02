using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class StringCastEncodingTests
{
    [Test]
    public async Task NullObjectCastToStringIsNullAndNonNullObjectHasNonNegativeLength()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("o", factory.ObjectType);
        var cast = factory.Cast(factory.StringType, factory.Variable(input));
        var isNull = factory.Binary(IrBinaryOperator.Equal, factory.Variable(input), factory.Null(factory.ObjectType));
        var castIsNull = factory.Binary(IrBinaryOperator.Equal, cast, factory.Null(factory.StringType));
        var nonNegLen = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, factory.Length(cast), factory.Integer(0));
        var claim = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.OrElse, factory.Unary(IrUnaryOperator.Not, isNull), castIsNull),
            nonNegLen
        );
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [input]
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ObjectCastToStringDoesNotProveFixedLength()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("o", factory.ObjectType);
        var cast = factory.Cast(factory.StringType, factory.Variable(input));
        var claim = factory.Binary(IrBinaryOperator.Equal, factory.Length(cast), factory.Integer(3));
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [input]
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ConcatenationRoundTrippedThroughObjectPreservesText()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var concat = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var roundTripped = factory.Cast(factory.StringType, factory.Cast(factory.ObjectType, concat));
        var claim = factory.Binary(IrBinaryOperator.StringEquals, roundTripped, concat);
        var query = new VerificationQuery(
            factory,
            [
                new(
                    factory,
                    factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(a), factory.Null(factory.StringType)),
                    new LoweredJustification(factory.CreateOperation())
                ),
                new(
                    factory,
                    factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(b), factory.Null(factory.StringType)),
                    new LoweredJustification(factory.CreateOperation())
                ),
            ],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [a, b]
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task ConcatenationRoundTrippedThroughObjectPreservesLiteralTextAndRefutesMismatch()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var concat = factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b));
        var roundTripped = factory.Cast(factory.StringType, factory.Cast(factory.ObjectType, concat));
        Assumption[] assumptions =
        [
            new(
                factory,
                factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(a), factory.String("x")),
                new LoweredJustification(factory.CreateOperation())
            ),
            new(
                factory,
                factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String("y")),
                new LoweredJustification(factory.CreateOperation())
            ),
        ];
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var matching = await new ProofKernel(session).VerifyAsync(
            new VerificationQuery(
                factory,
                [.. assumptions],
                new Goal(
                    factory,
                    factory.Binary(IrBinaryOperator.StringEquals, roundTripped, factory.String("xy")),
                    ProofDiagnosticKind.Postcondition,
                    new SourceLocationId(0)
                ),
                [a, b]
            ),
            TestContext.CurrentContext.CancellationToken
        );
        var mismatching = await new ProofKernel(session).VerifyAsync(
            new VerificationQuery(
                factory,
                [.. assumptions],
                new Goal(
                    factory,
                    factory.Binary(IrBinaryOperator.StringEquals, roundTripped, factory.String("xz")),
                    ProofDiagnosticKind.Postcondition,
                    new SourceLocationId(0)
                ),
                [a, b]
            ),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(matching, Is.TypeOf<ProvenOutcome>(), matching.ToString());
        Assert.That(mismatching, Is.Not.TypeOf<ProvenOutcome>(), mismatching.ToString());
    }

    [Test]
    public async Task SeparateConcatenationObjectsPreserveTextWithoutProvingIdentity()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.StringType);
        var b = factory.CreateVariable("b", factory.StringType);
        var first = factory.Cast(factory.ObjectType, factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b)));
        var second = factory.Cast(factory.ObjectType, factory.StringConcatEvaluation(factory.Variable(a), factory.Variable(b)));
        Assumption[] assumptions =
        [
            new(
                factory,
                factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(a), factory.String("x")),
                new LoweredJustification(factory.CreateOperation())
            ),
            new(
                factory,
                factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(b), factory.String("y")),
                new LoweredJustification(factory.CreateOperation())
            ),
        ];
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        Task<ProofOutcome> CheckAsync(IrTerm claim) =>
            new ProofKernel(session).VerifyAsync(
                new VerificationQuery(
                    factory,
                    [.. assumptions],
                    new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                    [a, b]
                ),
                TestContext.CurrentContext.CancellationToken
            );

        var sameObject = await CheckAsync(factory.Binary(IrBinaryOperator.Equal, first, second));
        var distinctObject = await CheckAsync(factory.Binary(IrBinaryOperator.NotEqual, first, second));
        var distinctFromWrongLiteral = await CheckAsync(
            factory.Binary(IrBinaryOperator.NotEqual, first, factory.Cast(factory.ObjectType, factory.String("xz")))
        );
        var distinctFromSameLiteral = await CheckAsync(
            factory.Binary(IrBinaryOperator.NotEqual, first, factory.Cast(factory.ObjectType, factory.String("xy")))
        );

        Assert.That(sameObject, Is.Not.TypeOf<ProvenOutcome>(), sameObject.ToString());
        Assert.That(distinctObject, Is.Not.TypeOf<ProvenOutcome>(), distinctObject.ToString());
        Assert.That(distinctFromWrongLiteral, Is.TypeOf<ProvenOutcome>(), distinctFromWrongLiteral.ToString());
        Assert.That(distinctFromSameLiteral, Is.Not.TypeOf<ProvenOutcome>(), distinctFromSameLiteral.ToString());
    }

    [TestCase("int")]
    [TestCase("byte")]
    [TestCase("string")]
    public async Task StringCastToSequenceDoesNotProveLength(string elementKind)
    {
        var factory = new IrFactory();
        var elementType = elementKind switch
        {
            "int" => factory.IntegerType,
            "byte" => factory.GetOrCreateIntegerType(8, false),
            "string" => factory.StringType,
            _ => throw new ArgumentOutOfRangeException(nameof(elementKind)),
        };
        var sequenceType = factory.GetOrCreateSequenceType(elementType);
        var cast = factory.Cast(sequenceType, factory.String("ab"));
        var claim = factory.Binary(IrBinaryOperator.Equal, factory.Length(cast), factory.Integer(2));
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            []
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task StringCastToUnrelatedReferenceDoesNotProveNonNull()
    {
        var factory = new IrFactory();
        var unrelated = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Test::Unrelated");
        var cast = factory.Cast(unrelated, factory.String("ab"));
        var claim = factory.Binary(IrBinaryOperator.NotEqual, cast, factory.Null(unrelated));
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            []
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.Not.TypeOf<ProvenOutcome>(), outcome.ToString());
    }

    [Test]
    public async Task StringCastToObjectRoundTripPreservesLiteralLength()
    {
        var factory = new IrFactory();
        var roundTripped = factory.Cast(factory.StringType, factory.Cast(factory.ObjectType, factory.String("ab")));
        var claim = factory.Binary(IrBinaryOperator.Equal, factory.Length(roundTripped), factory.Integer(2));
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(factory, claim, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            []
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), outcome.ToString());
    }
}
