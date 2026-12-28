using System.Collections.Immutable;
using IrMemberId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrMemberTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class HornInequalityStateTests
{
    [TestCase(32)]
    public async Task CountdownWithInequalityBodyHasKernelCheckedEstablishmentPreservationAndSafety(int width)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, true);
        var wideType = factory.GetOrCreateIntegerType(64, true);
        var variable = factory.CreateVariable("remaining", type);
        var current = factory.Variable(variable);
        var relation = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            "invariant:countdown",
            factory.BooleanType,
            isStatic: true,
            type
        );
        var atom = factory.PureOpaque(relation, null, current);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(type, 3));
        var guard = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, factory.Cast(wideType, current), factory.Integer(wideType, 1));
        var next = factory.Binary(IrBinaryOperator.Subtract, current, factory.Integer(type, 1));
        var safety = factory.Binary(IrBinaryOperator.NotEqual, current, factory.Integer(type, -1));
        var compoundBody = factory.Binary(IrBinaryOperator.AndAlso, atom, safety);
        var statesBuilder = ImmutableDictionary.CreateBuilder<IrMemberId, ImmutableArray<IrTerm>>();
        statesBuilder[relation] = [current];
        var states = statesBuilder.ToImmutable();
        ImmutableArray<VerificationQuery> clauses =
        [
            Query(factory, [initial], atom),
            Query(factory, [compoundBody, guard], factory.PureOpaque(relation, null, next)),
            Query(factory, [atom], safety),
        ];

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Does.ContainKey(relation));

        var invariant = proposals[relation];
        var preserved = IrSubstitution.Substitute(factory, invariant, variable, next);
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(backend);

        Assert.That(
            await kernel.VerifyAsync(Query(factory, [initial], invariant), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [invariant, guard], preserved), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [invariant], safety), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
    }

    private static VerificationQuery Query(IrFactory factory, IEnumerable<IrTerm> assumptions, IrTerm goal)
    {
        System.ArgumentNullException.ThrowIfNull(assumptions);
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(goal);
        return new(
            factory,
            assumptions.Select(predicate => new Assumption(factory, predicate, new LoweredJustification(factory.CreateOperation()))),
            new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0))
        );
    }
}
