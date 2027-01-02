using System.Collections.Immutable;
using IrMemberId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrMemberTag>;
using IrTypeId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrTypeTag>;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class HornConditionalHeadStateTests
{
    [Test]
    public async Task SafeConditionalTransitionProducesKernelCheckedInvariant()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("current", factory.IntegerType);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var condition = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(2));
        var nextTrue = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var nextFalse = current;
        var safety = factory.Binary(IrBinaryOperator.LessThanOrEqual, current, factory.Integer(3));
        var (relation, states, clauses) = ConditionalSystem(
            factory,
            factory.IntegerType,
            current,
            initial,
            guard,
            relationAtom => factory.Conditional(
                condition,
                factory.PureOpaque(relationAtom, null, nextTrue),
                factory.PureOpaque(relationAtom, null, nextFalse)
            ),
            safety,
            "invariant:conditional-safe-branch"
        );

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Does.ContainKey(relation));

        var invariant = proposals[relation];
        var preservedTrue = IrSubstitution.Substitute(factory, invariant, variable, nextTrue);
        var preservedFalse = IrSubstitution.Substitute(factory, invariant, variable, nextFalse);
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(backend);

        Assert.That(
            await kernel.VerifyAsync(Query(factory, [initial], invariant), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [invariant, guard, condition], preservedTrue), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [invariant, guard, factory.Unary(IrUnaryOperator.Not, condition)], preservedFalse), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [invariant], safety), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
    }

    [Test]
    public async Task SafeGuardedConditionalWithTrueElseProducesKernelCheckedInvariant()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("current", factory.IntegerType);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var safety = factory.Binary(IrBinaryOperator.LessThanOrEqual, current, factory.Integer(3));
        var (relation, states, clauses) = ConditionalSystem(
            factory,
            factory.IntegerType,
            current,
            initial,
            factory.Boolean(true),
            relationAtom => factory.Conditional(
                guard,
                factory.PureOpaque(relationAtom, null, next),
                factory.Boolean(true)
            ),
            safety,
            "invariant:conditional-safe-true-else"
        );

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

    [Test]
    public void UnsafeConditionalElseBranchCannotProduceProposal()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("current", factory.IntegerType);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var condition = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(2));
        var nextTrue = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var nextFalse = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(5));
        var safety = factory.Binary(IrBinaryOperator.LessThanOrEqual, current, factory.Integer(3));
        var (_, states, clauses) = ConditionalSystem(
            factory,
            factory.IntegerType,
            current,
            initial,
            guard,
            relationAtom => factory.Conditional(
                condition,
                factory.PureOpaque(relationAtom, null, nextTrue),
                factory.PureOpaque(relationAtom, null, nextFalse)
            ),
            safety,
            "invariant:conditional-unsafe-branch"
        );

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    [Test]
    public void ReachableFalseConditionalElseBranchCannotProduceProposal()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("current", factory.IntegerType);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var condition = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(2));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var safety = factory.Binary(IrBinaryOperator.LessThanOrEqual, current, factory.Integer(3));
        var (_, states, clauses) = ConditionalSystem(
            factory,
            factory.IntegerType,
            current,
            initial,
            guard,
            relationAtom => factory.Conditional(
                condition,
                factory.PureOpaque(relationAtom, null, next),
                factory.Boolean(false)
            ),
            safety,
            "invariant:conditional-unsafe-false-else"
        );

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    [Test]
    public void ConditionalWithRelationInConditionFailsClosed()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("current", factory.IntegerType);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.Integer(0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var safety = factory.Binary(IrBinaryOperator.LessThanOrEqual, current, factory.Integer(3));
        var (_, states, clauses) = ConditionalSystem(
            factory,
            factory.IntegerType,
            current,
            initial,
            guard,
            relationAtom => factory.Conditional(
                factory.PureOpaque(relationAtom, null, current),
                factory.PureOpaque(relationAtom, null, next),
                factory.Boolean(true)
            ),
            safety,
            "invariant:conditional-relation-in-cond"
        );

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    private static (
        IrMemberId Relation,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> States,
        ImmutableArray<VerificationQuery> Clauses
    ) ConditionalSystem(
        IrFactory factory,
        IrTypeId type,
        IrTerm current,
        IrTerm initial,
        IrTerm guard,
        Func<IrMemberId, IrTerm> stepGoal,
        IrTerm safety,
        string name
    )
    {
        var relation = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            name,
            factory.BooleanType,
            isStatic: true,
            type
        );
        var atom = factory.PureOpaque(relation, null, current);
        var statesBuilder = ImmutableDictionary.CreateBuilder<IrMemberId, ImmutableArray<IrTerm>>();
        statesBuilder[relation] = [current];
        ImmutableArray<VerificationQuery> clauses =
        [
            Query(factory, [initial], atom),
            Query(factory, [atom, guard], stepGoal(relation)),
            Query(factory, [atom], safety),
        ];
        return (relation, statesBuilder.ToImmutable(), clauses);
    }

    private static VerificationQuery Query(IrFactory factory, IEnumerable<IrTerm> assumptions, IrTerm goal)
    {
        return new(
            factory,
            assumptions.Select(predicate => new Assumption(factory, predicate, new LoweredJustification(factory.CreateOperation()))),
            new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0))
        );
    }
}
