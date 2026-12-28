using System.Collections.Immutable;
using System.Reflection;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;
using OperationId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrOperationTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
internal sealed class ProofKernelTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task JaggedArrayWitnessesRespectTheSupportedArrayDepth(bool extraLevel)
    {
        var factory = new IrFactory();
        var row = factory.GetOrCreateSequenceType(factory.IntegerType);
        var outer = factory.GetOrCreateSequenceType(row);
        var type = extraLevel ? factory.GetOrCreateSequenceType(outer) : outer;
        var variable = factory.CreateVariable("rows", type);
        var predicate = factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(variable), factory.Null(type));
        var query = new VerificationQuery(factory, [], new Goal(factory, predicate,
            ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [variable]);
        var model = new BackendModel([KeyValuePair.Create(variable, factory.CreateNullValue(type))]);
        var outcome = await new ProofKernel(new StubBackend(BackendCheckResult.Satisfiable(model)))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf(extraLevel ? typeof(UnknownOutcome) : typeof(RefutedOutcome)));
    }

    [Test]
    public async Task UnsatCreatesAProvenOutcomeWithOnlyRequestedEvidence()
    {
        var fixture = CreateFixture();
        var secondOperation = fixture.Factory.CreateOperation("second");
        var query = new VerificationQuery(
            fixture.Factory,
            [
                new Assumption(
                    fixture.Factory,
                    fixture.Factory.Boolean(true),
                    new LoweredJustification(fixture.Operation)),
                new Assumption(
                    fixture.Factory,
                    fixture.Factory.Boolean(true),
                    new LoweredJustification(secondOperation))
            ],
            fixture.Goal);
        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Unsatisfiable([1])))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(((ProvenOutcome)outcome).Core.Length, Is.EqualTo(1));
        Assert.That(
            ((LoweredJustification)((ProvenOutcome)outcome).Core[0]).Operation,
            Is.EqualTo(secondOperation));
    }

    [Test]
    public async Task SatBecomesRefutedOnlyAfterConcreteReplay()
    {
        var fixture = CreateFixture();
        var model = new BackendModel([
            KeyValuePair.Create(fixture.Variable, fixture.Factory.CreateIntegerValue(0))
        ]);
        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(model)))
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(
            ((RefutedOutcome)outcome).Model.Assignments[fixture.Variable].Integer,
            Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TotalNominalReferenceWitnessesMustReplayTheRequestedIdentityPredicate(bool isNull)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node<T>");
        var variable = factory.CreateVariable("node", type);
        var predicate = factory.Binary(isNull ? IrBinaryOperator.NotEqual : IrBinaryOperator.Equal,
            factory.Variable(variable), factory.Null(type));
        var query = new VerificationQuery(factory, [], new Goal(factory, predicate,
            ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [variable]);
        var value = isNull ? factory.CreateNullValue(type) : factory.CreateReferenceValue(type, new object());
        var outcome = await new ProofKernel(new StubBackend(BackendCheckResult.Satisfiable(
            new BackendModel([KeyValuePair.Create(variable, value)])))).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MatchingNominalReferenceNamesDoNotAuthorizeForeignTypesOrFactories(bool foreignFactory)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node<T>");
        var variable = factory.CreateVariable("node", type);
        var other = foreignFactory ? new IrFactory() : factory;
        var otherType = other.GetOrCreateReferenceType(other.CreateIdentity(), "Node<T>");
        var query = new VerificationQuery(factory, [], new Goal(factory, factory.Boolean(false),
            ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [variable]);
        var outcome = await new ProofKernel(new StubBackend(BackendCheckResult.Satisfiable(
            new BackendModel([KeyValuePair.Create(variable, other.CreateReferenceValue(otherType, new object()))])))).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(((UnknownOutcome)outcome).Reason, Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
    }

    [Test]
    public async Task FormulaAndRequestedModelVariablesFormAnExactDeterministicSet()
    {
        var factory = new IrFactory();
        var integer = factory.CreateVariable("integer", factory.IntegerType);
        var boolean = factory.CreateVariable("boolean", factory.BooleanType);
        var formula = factory.CreateVariable("formula", factory.BooleanType);
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(
                factory,
                factory.Variable(formula),
                ProofDiagnosticKind.Postcondition,
                new SourceLocationId(0)),
            [boolean, integer]);
        var model = new BackendModel([
            KeyValuePair.Create(boolean, factory.CreateBooleanValue(true)),
            KeyValuePair.Create(integer, factory.CreateIntegerValue(42)),
            KeyValuePair.Create(formula, factory.CreateBooleanValue(false))
        ]);

        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(model)))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(query.ModelVariables, Has.Length.EqualTo(3));
        Assert.That(query.ModelVariables[0], Is.EqualTo(integer));
        Assert.That(query.ModelVariables[1], Is.EqualTo(boolean));
        Assert.That(query.ModelVariables[2], Is.EqualTo(formula));
        Assert.That(((RefutedOutcome)outcome).Model.Assignments, Has.Count.EqualTo(3));

        var invented = factory.CreateVariable("invented", factory.IntegerType);
        var inventedOutcome = await new ProofKernel(new StubBackend(
                BackendCheckResult.Satisfiable(new BackendModel(
                    model.Assignments.Append(KeyValuePair.Create(
                        invented, factory.CreateIntegerValue(7)))))))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(inventedOutcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(
            ((UnknownOutcome)inventedOutcome).Reason,
            Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
    }

    [Test]
    public async Task MissingOrMalformedRequestedModelBindingsAbstain()
    {
        var factory = new IrFactory();
        var integer = factory.CreateVariable("integer", factory.IntegerType);
        var text = factory.CreateVariable("text", factory.StringType);
        var goal = new Goal(
            factory,
            factory.Boolean(false),
            ProofDiagnosticKind.Postcondition,
            new SourceLocationId(0));
        var exactQuery = new VerificationQuery(factory, [], goal, [integer]);
        var missing = await new ProofKernel(new StubBackend(
                BackendCheckResult.Satisfiable(new BackendModel([]))))
            .VerifyAsync(exactQuery, TestContext.CurrentContext.CancellationToken);
        var wrongType = await new ProofKernel(new StubBackend(
                BackendCheckResult.Satisfiable(new BackendModel([
                    KeyValuePair.Create(integer, factory.CreateBooleanValue(false))
                ]))))
            .VerifyAsync(exactQuery, TestContext.CurrentContext.CancellationToken);
        var unsupported = await new ProofKernel(new StubBackend(
                BackendCheckResult.Satisfiable(new BackendModel([
                    KeyValuePair.Create(text, factory.CreateStringValue("value"))
                ]))))
            .VerifyAsync(new VerificationQuery(factory, [], goal, [text]), TestContext.CurrentContext.CancellationToken);

        // Total replay evaluates string models, so that counterexample replays.
        Assert.That(unsupported, Is.TypeOf<RefutedOutcome>());
        ImmutableArray<ProofOutcome> outcomes = [missing, wrongType];
        Assert.That(outcomes, Has.All.TypeOf<UnknownOutcome>());
        Assert.That(
            outcomes.Cast<UnknownOutcome>()
                .Select(static outcome => outcome.Reason),
            Has.All.EqualTo(AbstentionReason.CounterexampleReplayFailed));
    }

    [Test]
    public void RequestedModelVariablesMustBeUniqueAndFactoryOwned()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var foreignFactory = new IrFactory();
        var foreign = foreignFactory.CreateVariable("foreign", foreignFactory.IntegerType);
        var goal = new Goal(
            factory,
            factory.Boolean(false),
            ProofDiagnosticKind.Postcondition,
            new SourceLocationId(0));

        Assert.Throws<ArgumentException>(
            (Action)(() => _ = new VerificationQuery(
                factory, [], goal, [variable, variable])));
        Assert.Throws<ArgumentException>(
            (Action)(() => _ = new VerificationQuery(factory, [], goal, [foreign])));
    }

    [Test]
    public async Task ModelFromAnotherQueryCannotReplaceARequestedBinding()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var otherFactory = new IrFactory();
        var otherVariable = otherFactory.CreateVariable("value", otherFactory.IntegerType);
        var query = new VerificationQuery(factory, [],
            new Goal(factory, factory.Boolean(false), ProofDiagnosticKind.Postcondition,
                new SourceLocationId(0)), [variable]);
        var staleModel = new BackendModel([
            KeyValuePair.Create(otherVariable, otherFactory.CreateIntegerValue(1))
        ]);
        var validModel = new BackendModel([
            KeyValuePair.Create(variable, factory.CreateIntegerValue(1))
        ]);

        var stale = await new ProofKernel(new StubBackend(BackendCheckResult.Satisfiable(staleModel)))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        var valid = await new ProofKernel(new StubBackend(BackendCheckResult.Satisfiable(validModel)))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(stale, Is.TypeOf<UnknownOutcome>());
        Assert.That(((UnknownOutcome)stale).Reason,
            Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
        Assert.That(valid, Is.TypeOf<RefutedOutcome>());
    }

    [Test]
    public async Task SpuriousOrIncompleteModelsAbstain()
    {
        var fixture = CreateFixture();
        var trueModel = new BackendModel([
            KeyValuePair.Create(fixture.Variable, fixture.Factory.CreateIntegerValue(2))
        ]);
        var spurious = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(trueModel)))
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);
        var incomplete = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(new BackendModel([]))))
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            ((UnknownOutcome)spurious).Reason,
            Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
        Assert.That(
            ((UnknownOutcome)incomplete).Reason,
            Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
    }

    [TestCase(
        ProofDiagnosticKind.Postcondition,
        AbstentionReason.PostconditionMayBeUndefined)]
    [TestCase(
        ProofDiagnosticKind.InternalConsistency,
        AbstentionReason.InternalConsistencyMayBeUndefined)]
    [TestCase(
        ProofDiagnosticKind.Precondition,
        AbstentionReason.CounterexampleReplayFailed)]
    public async Task UndefinedGoalIsTypedSeparatelyFromReplayFailure(
        ProofDiagnosticKind diagnosticKind,
        AbstentionReason expectedReason)
    {
        var factory = new IrFactory();
        var divisor = factory.CreateVariable("divisor", factory.IntegerType);
        var boxType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Box");
        var read = factory.GetOrCreateMember(factory.CreateIdentity(), boxType, "Read", factory.IntegerType, isStatic: false);
        // A read through a null receiver faults even in Total IR.
        var predicate = factory.Binary(IrBinaryOperator.Equal,
            factory.PureOpaque(read, factory.Null(boxType)), factory.Variable(divisor));
        var query = new VerificationQuery(factory, [],
            new Goal(factory, predicate, diagnosticKind, new SourceLocationId(0)),
            [divisor]);
        var model = new BackendModel([
            KeyValuePair.Create(divisor, factory.CreateIntegerValue(0))
        ]);

        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(model))).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(((UnknownOutcome)outcome).Reason,
            Is.EqualTo(expectedReason));
    }

    [Test]
    public async Task OpaqueEvidenceCannotValidateARefutation()
    {
        var fixture = CreateFixture();
        var member = fixture.Factory.GetOrCreateMember(
            fixture.Factory.CreateIdentity(),
            fixture.Factory.ObjectType,
            "UnknownPredicate",
            fixture.Factory.BooleanType,
            isStatic: true);
        var query = new VerificationQuery(
            fixture.Factory,
            [
                new Assumption(
                    fixture.Factory,
                    fixture.Factory.PureOpaque(member, receiver: null),
                    new LoweredJustification(fixture.Operation))
            ],
            fixture.Goal);
        var model = new BackendModel([
            KeyValuePair.Create(fixture.Variable, fixture.Factory.CreateIntegerValue(0))
        ]);
        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Satisfiable(model)))
            .VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            ((UnknownOutcome)outcome).Reason,
            Is.EqualTo(AbstentionReason.CounterexampleReplayFailed));
    }

    [Test]
    public async Task BackendFailuresStayTypedAndUncacheable()
    {
        var fixture = CreateFixture();
        foreach (var pair in ImmutableArray.Create((BackendFailureReason.UnsupportedEncoding, AbstentionReason.UnsupportedEncoding), (BackendFailureReason.ResourceLimit, AbstentionReason.ResourceLimit), (BackendFailureReason.Timeout, AbstentionReason.Timeout), (BackendFailureReason.Unavailable, AbstentionReason.BackendUnavailable), (BackendFailureReason.InfrastructureFailure, AbstentionReason.InfrastructureFailure)
))
        {
            var outcome = await new ProofKernel(
                new StubBackend(BackendCheckResult.Unknown(pair.Item1)))
                .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);
            Assert.That(((UnknownOutcome)outcome).Reason, Is.EqualTo(pair.Item2));
        }
    }

    [Test]
    public async Task UnknownResultsWithProofPayloadsAreMalformed()
    {
        var fixture = CreateFixture();
        var model = new BackendModel([
            KeyValuePair.Create(
                fixture.Variable,
                fixture.Factory.CreateIntegerValue(0))]);
        var results = ImmutableArray.Create(new BackendCheckResult(
                BackendCheckStatus.Unknown,
                [],
                model,
                BackendFailureReason.Timeout), new BackendCheckResult(
                BackendCheckStatus.Unknown,
                [0],
                null,
                BackendFailureReason.Timeout)
);

        foreach (var result in results)
        {
            var outcome = await new ProofKernel(new StubBackend(result))
                .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

            Assert.That(outcome, Is.TypeOf<UnknownOutcome>());
            Assert.That(
                ((UnknownOutcome)outcome).Reason,
                Is.EqualTo(AbstentionReason.MalformedBackendResult));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task BackendExceptionsBecomeTypedInfrastructureFailures(
        bool throwSynchronously)
    {
        var fixture = CreateFixture();

        var outcome = await new ProofKernel(
                new ThrowingBackend(throwSynchronously))
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(
            ((UnknownOutcome)outcome).Reason,
            Is.EqualTo(AbstentionReason.InfrastructureFailure));
        Assert.That(outcome is ProvenOutcome or RefutedOutcome, Is.False);
    }

    [Test]
    public async Task AggregateCancellationPropagatesInsteadOfBecomingSemanticUnknown()
    {
        var fixture = CreateFixture();
        Func<Task> action = () => new ProofKernel(
                new AggregateCancellationBackend())
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(action, Throws.TypeOf<AggregateException>());
    }

    [Test]
    public async Task MalformedUnsatCoreCannotCreateAProof()
    {
        var fixture = CreateFixture();
        var outcome = await new ProofKernel(
            new StubBackend(BackendCheckResult.Unsatisfiable([4])))
            .VerifyAsync(fixture.Query, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            ((UnknownOutcome)outcome).Reason,
            Is.EqualTo(AbstentionReason.MalformedBackendResult));
    }

    [Test]
    public async Task CancellationPropagatesInsteadOfBecomingSemanticUnknown()
    {
        var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Func<Task> action = () => new ProofKernel(
                new StubBackend(BackendCheckResult.Unsatisfiable([])))
            .VerifyAsync(fixture.Query, cancellation.Token);

        await Assert.ThatAsync(action, Throws.TypeOf<OperationCanceledException>());
    }

    private static Fixture CreateFixture()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var operation = factory.CreateOperation("comparison");
        var predicate = factory.Binary(
            IrBinaryOperator.GreaterThan,
            factory.Variable(variable),
            factory.Integer(0));
        var assumption = new Assumption(
            factory,
            factory.Boolean(true),
            new LoweredJustification(operation));
        var goal = new Goal(
            factory,
            predicate,
            ProofDiagnosticKind.Precondition,
            new SourceLocationId(0));
        return new Fixture(
            factory,
            variable,
            operation,
            goal,
            new VerificationQuery(factory, [assumption], goal));
    }

    private sealed class StubBackend(BackendCheckResult result) : ISmtBackend
    {
        private readonly BackendCheckResult _result = (result ?? throw new System.ArgumentNullException(nameof(result)));

        public Task<BackendCheckResult> CheckAsync(
            VerificationQuery query,
            CancellationToken cancellationToken)
        {
            System.ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_result);
        }
    }

    private sealed class ThrowingBackend(bool throwSynchronously) : ISmtBackend
    {
        private readonly bool _throwSynchronously = throwSynchronously;

        public Task<BackendCheckResult> CheckAsync(
            VerificationQuery query,
            CancellationToken cancellationToken)
        {
            System.ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();
            if (_throwSynchronously)
            {
                throw new InvalidOperationException("Synchronous backend failure.");
            }

            return Task.FromException<BackendCheckResult>(
                new InvalidOperationException("Asynchronous backend failure."));
        }
    }

    private sealed class AggregateCancellationBackend : ISmtBackend
    {
        public Task<BackendCheckResult> CheckAsync(
            VerificationQuery query,
            CancellationToken cancellationToken)
        {
            System.ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromException<BackendCheckResult>(
                new AggregateException(
                    new TaskCanceledException("Backend task cancellation.")));
        }
    }

    private sealed class Fixture(
        IrFactory factory,
        IrVarId variable,
        OperationId operation,
        Goal goal,
        VerificationQuery query)
    {
        internal IrFactory Factory { get; } = (factory ?? throw new System.ArgumentNullException(nameof(factory)));
        internal IrVarId Variable { get; } = (variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : variable);
        internal OperationId Operation { get; } = (operation.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(operation)) : operation);
        internal Goal Goal { get; } = (goal ?? throw new System.ArgumentNullException(nameof(goal)));
        internal VerificationQuery Query { get; } = (query ?? throw new System.ArgumentNullException(nameof(query)));
    }
}
