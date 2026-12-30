using System.Collections.Immutable;
using Microsoft.Z3;
using IrMemberId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrMemberTag>;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class HornInvariantSearchBehaviorTests
{
    [Test]
    public async Task BoundedCounterProducesKernelProvableSafetyProposal()
    {
        var (factory, counter, relation, states, clauses) = CounterSystem();
        var proposals = HornInvariantSearch.Propose(factory, clauses, states, 1_000_000, TestContext.CurrentContext.CancellationToken);

        Assert.That(proposals, Does.ContainKey(relation));

        var invariant = proposals[relation];
        using var solver = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(solver);
        var nonnegative = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, factory.Variable(counter), factory.Integer(0));
        var initialization = Query(factory, [Assume(factory, Equal(factory, factory.Variable(counter), factory.Integer(0)))], invariant);
        var safety = Query(factory, [Assume(factory, invariant)], nonnegative);

        Assert.That(await kernel.VerifyAsync(initialization, TestContext.CurrentContext.CancellationToken), Is.TypeOf<ProvenOutcome>());
        Assert.That(await kernel.VerifyAsync(safety, TestContext.CurrentContext.CancellationToken), Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public void ReachableCounterexampleCannotYieldAnInvariantProposal()
    {
        var (factory, counter, relation, states, clauses) = CounterSystem();
        var falseGoal = factory.Binary(IrBinaryOperator.LessThan, factory.Variable(counter), factory.Integer(3));
        var unsafeClauses = clauses
            .Take(2)
            .Append(Query(factory, [Assume(factory, Relation(factory, relation, factory.Variable(counter)))], falseGoal))
            .ToImmutableArray();

        var proposals = HornInvariantSearch.Propose(
            factory,
            unsafeClauses,
            states,
            1_000_000,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    [Test]
    public void ProjectionOfNestedArraySelectsTerminates()
    {
        var (factory, _, _, states, clauses) = CounterSystem();
        _ = HornInvariantSearch.Propose(factory, clauses, states, 1_000_000, TestContext.CurrentContext.CancellationToken);

        using var context = new Context();
        context.UpdateParamValue("rlimit", "1000000");
        using var solver = context.MkSolver("HORN");
        solver.FromString(
            """
            (declare-fun Q ((Array Int Int Int)) Bool)
            (assert (forall ((a (Array Int Int Int)))
              (=> (= (select a (select a 0 0) 0) 0) (Q (store a 0 0 1)))))
            (assert (forall ((b (Array Int Int Int))) (not (Q b))))
            """
        );

        Assert.That(solver.Check(), Is.EqualTo(Status.UNSATISFIABLE));
    }

    private static (
        IrFactory Factory,
        IrVarId Counter,
        IrMemberId Relation,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> States,
        ImmutableArray<VerificationQuery> Clauses
    ) CounterSystem()
    {
        var factory = new IrFactory();
        var counter = factory.CreateVariable("counter", factory.IntegerType);
        var current = factory.Variable(counter);
        var relation = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            "invariant:counter",
            factory.BooleanType,
            isStatic: true,
            factory.IntegerType
        );
        var stateBuilder = ImmutableDictionary.CreateBuilder<IrMemberId, ImmutableArray<IrTerm>>();
        stateBuilder[relation] = [current];
        var state = stateBuilder.ToImmutable();
        var atZero = Equal(factory, current, factory.Integer(0));
        var belowThree = factory.Binary(IrBinaryOperator.LessThan, current, factory.Integer(3));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.Integer(1));
        var nonnegative = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, current, factory.Integer(0));
        ImmutableArray<VerificationQuery> clauses =
        [
            Query(factory, [Assume(factory, atZero)], Relation(factory, relation, current)),
            Query(
                factory,
                [Assume(factory, Relation(factory, relation, current)), Assume(factory, belowThree)],
                Relation(factory, relation, next)
            ),
            Query(factory, [Assume(factory, Relation(factory, relation, current))], nonnegative),
        ];
        return (factory, counter, relation, state, clauses);
    }

    private static IrOpaqueTerm Relation(IrFactory factory, IrMemberId member, IrTerm state)
    {
        if (member.IsDefault)
        {
            throw new System.ArgumentOutOfRangeException(nameof(member));
        }
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(state);
        return factory.PureOpaque(member, receiver: null, state);
    }

    private static IrTerm Equal(IrFactory factory, IrTerm left, IrTerm right)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return factory.Binary(IrBinaryOperator.Equal, left, right);
    }

    private static Assumption Assume(IrFactory factory, IrTerm predicate)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(predicate);
        return new(factory, predicate, new LoweredJustification(factory.CreateOperation()));
    }

    private static VerificationQuery Query(IrFactory factory, IEnumerable<Assumption> assumptions, IrTerm goal)
    {
        ArgumentNullException.ThrowIfNull(assumptions);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(goal);
        return new(factory, assumptions, new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)));
    }
}
