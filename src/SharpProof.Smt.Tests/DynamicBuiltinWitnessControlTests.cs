using System.Collections.Immutable;
using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class DynamicBuiltinWitnessControlTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DistinctArrayTypesRequireConcreteAliasReplay(bool requireAlias)
    {
        var factory = new IrFactory();
        var first = factory.CreateVariable("first", factory.GetOrCreateSequenceType(factory.BooleanType));
        var second = factory.CreateVariable("second", factory.GetOrCreateSequenceType(factory.IntegerType));
        var assumptionsBuilder = ImmutableArray.CreateBuilder<Assumption>();
        foreach (var variable in ImmutableArray.Create(first, second))
        {
            assumptionsBuilder.Add(
                new Assumption(
                    factory,
                    factory.Binary(IrBinaryOperator.Equal, factory.Length(factory.Variable(variable)), factory.Integer(1)),
                    new LoweredJustification(factory.CreateOperation())
                )
            );
        }
        if (requireAlias)
        {
            assumptionsBuilder.Add(
                new Assumption(
                    factory,
                    factory.Binary(
                        IrBinaryOperator.Equal,
                        factory.Cast(factory.ObjectType, factory.Variable(first)),
                        factory.Cast(factory.ObjectType, factory.Variable(second))
                    ),
                    new LoweredJustification(factory.CreateOperation())
                )
            );
        }
        var assumptions = assumptionsBuilder.ToImmutable();
        var query = new VerificationQuery(
            factory,
            assumptions,
            new Goal(factory, factory.Boolean(false), ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [first, second]
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, requireAlias ? Is.Not.TypeOf<RefutedOutcome>() : Is.TypeOf<RefutedOutcome>(), outcome.ToString());
    }
}
