using System.Collections.Immutable;
using IrMemberId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrMemberTag>;
using IrTypeId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrTypeTag>;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class HornUnsignedComparisonStateTests
{
    [Test]
    public void UnsafeUnsignedCountupToMaxValueCannotProduceProposal()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, 0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, uint.MaxValue));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, 1));
        var (relation, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-unsafe-lt");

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
    public void UnsafeUnsigned64CountupToMaxValueCannotProduceProposal()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, 0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, ulong.MaxValue));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, 1));
        var (_, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned64-unsafe-lt");

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    [TestCase("<=", uint.MaxValue - 1, "<", 1UL)]
    [TestCase(">", 0UL, ">", uint.MaxValue - 1)]
    [TestCase(">=", 1UL, ">=", uint.MaxValue)]
    public void UnsafeUnsignedBoundaryLoopsCannotProduceProposal(
        string guardOperator,
        ulong guardBound,
        string safetyOperator,
        ulong safetyBound
    )
    {
        var guardOp = ParseOperator(guardOperator);
        var safetyOp = ParseOperator(safetyOperator);
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var countdown = guardOp is IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual;
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, countdown ? uint.MaxValue : 0UL));
        var guard = factory.Binary(guardOp, current, factory.IntegerBits(type, guardBound));
        var next = factory.Binary(
            countdown ? IrBinaryOperator.Subtract : IrBinaryOperator.Add,
            current,
            factory.IntegerBits(type, 1)
        );
        var safety = factory.Binary(safetyOp, current, factory.IntegerBits(type, safetyBound));
        var (_, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-unsafe-op");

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
    public void UnsafeUnsignedUnderflowCannotProduceProposal()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, 0));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, 5));
        var next = factory.Binary(IrBinaryOperator.Subtract, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, 5));
        var (_, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-underflow");

        var proposals = HornInvariantSearch.Propose(
            factory,
            clauses,
            states,
            IrSmtBackendOptions.DefaultQueryRlimit,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(proposals, Is.Empty);
    }

    [TestCase("<", 3UL, "<=", 3UL)]
    [TestCase("<=", 2UL, "<", 4UL)]
    public async Task SafeUnsignedCountupHasKernelCheckedProposal(
        string guardOperator,
        ulong guardBound,
        string safetyOperator,
        ulong safetyBound
    )
    {
        var guardOp = ParseOperator(guardOperator);
        var safetyOp = ParseOperator(safetyOperator);
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, 0));
        var guard = factory.Binary(guardOp, current, factory.IntegerBits(type, guardBound));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(safetyOp, current, factory.IntegerBits(type, safetyBound));
        var (relation, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-safe-up");

        await AssertKernelCheckedProposalAsync(factory, variable, relation, states, clauses, initial, guard, next, safety);
    }

    [TestCase(">", 0UL, "<=", 3UL)]
    [TestCase(">=", 1UL, "<=", 3UL)]
    public async Task SafeUnsignedCountdownHasKernelCheckedProposal(
        string guardOperator,
        ulong guardBound,
        string safetyOperator,
        ulong safetyBound
    )
    {
        var guardOp = ParseOperator(guardOperator);
        var safetyOp = ParseOperator(safetyOperator);
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, 3));
        var guard = factory.Binary(guardOp, current, factory.IntegerBits(type, guardBound));
        var next = factory.Binary(IrBinaryOperator.Subtract, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(safetyOp, current, factory.IntegerBits(type, safetyBound));
        var (relation, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-safe-down");

        await AssertKernelCheckedProposalAsync(factory, variable, relation, states, clauses, initial, guard, next, safety);
    }

    [Test]
    public async Task SafeUnsignedHighRangeCountupHasKernelCheckedProposal()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, false);
        var variable = factory.CreateVariable("current", type);
        var current = factory.Variable(variable);
        var initial = factory.Binary(IrBinaryOperator.Equal, current, factory.IntegerBits(type, uint.MaxValue - 2));
        var guard = factory.Binary(IrBinaryOperator.LessThan, current, factory.IntegerBits(type, uint.MaxValue));
        var next = factory.Binary(IrBinaryOperator.Add, current, factory.IntegerBits(type, 1));
        var safety = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, current, factory.IntegerBits(type, uint.MaxValue - 2));
        var (relation, states, clauses) = System(factory, type, current, initial, guard, next, safety, "invariant:unsigned-safe-high");

        await AssertKernelCheckedProposalAsync(factory, variable, relation, states, clauses, initial, guard, next, safety);
    }

    private static async Task AssertKernelCheckedProposalAsync(
        IrFactory factory,
        IrVarId variable,
        IrMemberId relation,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> states,
        ImmutableArray<VerificationQuery> clauses,
        IrTerm initial,
        IrTerm guard,
        IrTerm next,
        IrTerm safety
    )
    {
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

    private static (
        IrMemberId Relation,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> States,
        ImmutableArray<VerificationQuery> Clauses
    ) System(
        IrFactory factory,
        IrTypeId type,
        IrTerm current,
        IrTerm initial,
        IrTerm guard,
        IrTerm next,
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
            Query(factory, [atom, guard], factory.PureOpaque(relation, null, next)),
            Query(factory, [atom], safety),
        ];
        return (relation, statesBuilder.ToImmutable(), clauses);
    }

    private static IrBinaryOperator ParseOperator(string symbol) =>
        symbol switch
        {
            "<" => IrBinaryOperator.LessThan,
            "<=" => IrBinaryOperator.LessThanOrEqual,
            ">" => IrBinaryOperator.GreaterThan,
            ">=" => IrBinaryOperator.GreaterThanOrEqual,
            _ => throw new ArgumentOutOfRangeException(nameof(symbol)),
        };

    private static VerificationQuery Query(IrFactory factory, IEnumerable<IrTerm> assumptions, IrTerm goal)
    {
        return new(
            factory,
            assumptions.Select(predicate => new Assumption(factory, predicate, new LoweredJustification(factory.CreateOperation()))),
            new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0))
        );
    }
}
