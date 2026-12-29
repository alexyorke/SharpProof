using System.Numerics;
using SharpProof.Ir;
using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
[Platform("Linux")]
public sealed class NativeQueryTests
{
    [Test]
    public async Task SessionChecksBothOutcomesAndReusesTheContextForProof()
    {
        TestRepository.RequireCanonicalContainer();
        var token = TestContext.CurrentContext.CancellationToken;
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.GetOrCreateIntegerType(32, true));
        var one = factory.Integer(1);
        var equalsOne = factory.Binary(IrBinaryOperator.Equal, factory.Variable(x), one);
        var equalsTwo = factory.Binary(IrBinaryOperator.Equal, factory.Variable(x), factory.Integer(2));
        var assumption = new Assumption(factory, equalsOne, new LoweredJustification(factory.CreateOperation()));
        var valid = new VerificationQuery(
            factory,
            [assumption],
            new Goal(factory, equalsOne, ProofDiagnosticKind.Postcondition, new SourceLocationId(0))
        );
        var invalid = new VerificationQuery(
            factory,
            [assumption],
            new Goal(factory, equalsTwo, ProofDiagnosticKind.Postcondition, new SourceLocationId(0))
        );
        var options = new IrSmtBackendOptions();
        using var session = new CallableSolverSession(factory, options);
        var validResult = await session.CheckAsync(valid, token);
        var invalidResult = await session.CheckAsync(invalid, token);
        var proof = await new ProofKernel(session).VerifyAsync(valid, token);

        Assert.That(validResult.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(validResult.FailureReason, Is.EqualTo(BackendFailureReason.None));
        Assert.That(invalidResult.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(invalidResult.FailureReason, Is.EqualTo(BackendFailureReason.None));
        Assert.That(invalidResult.Model!.Assignments[x].IntegerNumericValue, Is.EqualTo(BigInteger.One));
        Assert.That(session.ConsumedResourceCount, Is.Positive);
        Assert.That(proof, Is.InstanceOf<ProvenOutcome>());
    }
}
