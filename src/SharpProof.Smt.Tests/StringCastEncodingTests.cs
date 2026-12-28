using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class StringCastEncodingTests
{
    // Casting an object reference to string preserves the reference identity
    // (including null and non-negative string length) without conflating
    // unrelated runtime types.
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
}
