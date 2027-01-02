using System.Collections.Immutable;
using System.Numerics;
using System.Reflection;
using Microsoft.Z3;
using Goal = SharpProof.Smt.Goal;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class CallableSolverSessionTests
{
    [TestCase(32, true, 2147483647UL, 2147483648UL)]
    [TestCase(64, false, ulong.MaxValue, 0UL)]
    public async Task ArithmeticWrapsAtTheDeclaredWidth(int width, bool isSigned, ulong input, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, isSigned);
        var x = factory.CreateVariable("x", type);
        var term = factory.Binary(IrBinaryOperator.Add, factory.Variable(x), factory.IntegerBits(type, 1));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(
            Query(
                factory,
                [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(type, input)))],
                Equal(factory, term, factory.IntegerBits(type, expected))
            ),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(session.ConsumedResourceCount, Is.GreaterThan(0));
    }

    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task SignedAndUnsignedComparisonsUseTheirOwnOrdering(bool isSigned, bool less)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, isSigned);
        var x = factory.CreateVariable("x", type);
        var predicate = factory.Binary(IrBinaryOperator.LessThan, factory.Variable(x), factory.IntegerBits(type, 127));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var result = await session.CheckAsync(
            Query(
                factory,
                [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(type, 128)))],
                Equal(factory, predicate, factory.Boolean(less))
            ),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public async Task WidenedConstantSumEqualsTheWidenedWrappedSum(bool isSigned, bool constantFirst)
    {
        foreach (var op in new[] { IrBinaryOperator.Add, IrBinaryOperator.Subtract })
        {
            if (constantFirst && op == IrBinaryOperator.Subtract)
            {
                continue;
            }
            foreach (var k in new[] { 0UL, 1UL, 2UL, 127UL, 128UL, 254UL, 255UL })
            {
                var factory = new IrFactory();
                var source = factory.GetOrCreateIntegerType(8, isSigned);
                var target = factory.GetOrCreateIntegerType(16, true);
                var x = factory.CreateVariable("x", source);
                var y = factory.CreateVariable("y", source);
                var constant = factory.IntegerBits(source, k);
                var sum = constantFirst
                    ? factory.Binary(op, constant, factory.Variable(x))
                    : factory.Binary(op, factory.Variable(x), constant);
                var wrapped = constantFirst
                    ? factory.Binary(op, factory.IntegerBits(source, k), factory.Variable(x))
                    : factory.Binary(op, factory.Variable(x), factory.IntegerBits(source, k));
                using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
                var outcome = await new ProofKernel(session).VerifyAsync(
                    Query(
                        factory,
                        [Assume(factory, Equal(factory, factory.Variable(y), wrapped))],
                        Equal(factory, factory.Cast(target, sum), factory.Cast(target, factory.Variable(y)))
                    ),
                    TestContext.CurrentContext.CancellationToken
                );
                Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), () => op + " " + k);
            }
        }
    }

    [TestCase(8, true, 255UL, 64, false, ulong.MaxValue)]
    [TestCase(8, false, 255UL, 32, true, 255UL)]
    [TestCase(64, false, ulong.MaxValue, 8, true, 255UL)]
    [TestCase(32, true, 2147483648UL, 32, false, 2147483648UL)]
    public async Task CastsExtendBySourceSignednessAndTruncateBits(
        int sourceWidth,
        bool sourceSigned,
        ulong input,
        int targetWidth,
        bool targetSigned,
        ulong expected
    )
    {
        var factory = new IrFactory();
        var source = factory.GetOrCreateIntegerType(sourceWidth, sourceSigned);
        var target = factory.GetOrCreateIntegerType(targetWidth, targetSigned);
        var x = factory.CreateVariable("x", source);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(
            Query(
                factory,
                [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(source, input)))],
                Equal(factory, factory.Cast(target, factory.Variable(x)), factory.IntegerBits(target, expected))
            ),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task InactiveBodyAssumptionsAndPreviousGoalsDoNotLeakIntoLaterQueries()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        var negative = Assume(factory, factory.Unary(IrUnaryOperator.Not, factory.Variable(flag)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var contradictory = await session.CheckAsync(
            Query(factory, [positive, negative], factory.Boolean(false)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(contradictory.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));

        ImmutableArray<int> contradictoryIndices = [0, 1];

        Assert.That(contradictory.UnsatCore, Is.EquivalentTo(contradictoryIndices));

        var feasible = await session.CheckAsync(
            Query(factory, [positive], factory.Boolean(false)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(feasible.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(feasible.Model!.Assignments[flag].Boolean, Is.True);

        var first = Query(factory, [], factory.Variable(flag));
        var second = Query(factory, [], factory.Unary(IrUnaryOperator.Not, factory.Variable(flag)));
        foreach (var query in ImmutableArray.Create(first, second, first))
        {
            var result = await session.CheckAsync(query, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
            Assert.That(new IrInterpreter(factory).Evaluate(query.Goal.Predicate, result.Model!.Assignments).Value!.Boolean, Is.False);
        }
    }

    [Test]
    public async Task CoreIndicesReferToCurrentAssumptionOrderAndDistinctEvidence()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        var otherPositive = Assume(factory, factory.Variable(flag));
        var irrelevant = Assume(factory, factory.Boolean(true));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var first = await session.CheckAsync(
            Query(factory, [irrelevant, positive], factory.Variable(flag)),
            TestContext.CurrentContext.CancellationToken
        );
        ImmutableArray<int> secondIndex = [1];
        ImmutableArray<int> firstIndex = [0];

        Assert.That(first.UnsatCore, Is.EqualTo(secondIndex));

        var reordered = await session.CheckAsync(
            Query(factory, [positive, irrelevant], factory.Variable(flag)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(reordered.UnsatCore, Is.EqualTo(firstIndex));

        var differentEvidence = await session.CheckAsync(
            Query(factory, [irrelevant, otherPositive], factory.Variable(flag)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(differentEvidence.UnsatCore, Is.EqualTo(secondIndex));

        var trueGoal = await session.CheckAsync(Query(factory, [], factory.Boolean(true)), TestContext.CurrentContext.CancellationToken);

        Assert.That(trueGoal.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(trueGoal.UnsatCore, Is.Empty);
    }

    [Test]
    public async Task ModelProjectionExcludesPreviousVariablesAndCompletesExplicitUnusedInputs()
    {
        var factory = new IrFactory();
        var old = factory.CreateVariable("old", factory.BooleanType);
        var current = factory.CreateVariable("current", factory.GetOrCreateIntegerType(64, false));
        var unusedBoolean = factory.CreateVariable("unused-boolean", factory.BooleanType);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        await session.CheckAsync(Query(factory, [], factory.Variable(old)), TestContext.CurrentContext.CancellationToken);
        var result = await session.CheckAsync(
            Query(factory, [], factory.Boolean(false), [current, unusedBoolean]),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(result.Model!.Assignments.Keys, Is.EquivalentTo(ImmutableArray.Create(current, unusedBoolean)));
        Assert.That(result.Model.Assignments[current].Type, Is.EqualTo(factory.GetVariableInfo(current).Type));
        Assert.That(result.Model.Assignments[unusedBoolean].Kind, Is.EqualTo(IrValueKind.Boolean));
    }

    [Test]
    public async Task Unsigned64ModelReplaysBoundInputThroughTheActualOriginalCall()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var input = factory.CreateVariable("input", type);
        var bodyInput = factory.CreateVariable("body-input", type);
        var result = factory.CreateVariable("result", type);
        var member = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "Identity", type, true, [type]);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Havoc(entry, factory.CreateOperation(), IrHavocKind.Variables, IrHavocOrigin.Input, bodyInput);
        var callInstruction = builder.Call(entry, factory.CreateOperation(), result, member, null, factory.Variable(bodyInput));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(result));
        var calls = 0;
        var replay = new CallableReplayContext(
            builder.Build(),
            false,
            ImmutableDictionary<IrVarId, IrVarId>.Empty.Add(bodyInput, input),
            ImmutableDictionary<IrVarId, IrVarId?>.Empty,
            [result],
            factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(result), factory.Variable(input)),
            ImmutableDictionary<IrVarId, (BigInteger, BigInteger)>.Empty.Add(input, (0, ulong.MaxValue)),
            100,
            ImmutableHashSet.Create(callInstruction.Id),
            postconditionGuard: factory.Boolean(true),
            replayOptions: new IrProgramReplayOptions(_ =>
                throw new InvalidOperationException("External input substitution is forbidden.")
            ),
            callHost: (call, _, arguments) =>
            {
                ArgumentNullException.ThrowIfNull(call);
                Assert.That(call.Member, Is.EqualTo(member));
                Assert.That(arguments.Single().IntegerBits, Is.EqualTo(ulong.MaxValue));
                calls++;
                return arguments[0];
            }
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyCallableAsync(
            Query(
                factory,
                [Assume(factory, Equal(factory, factory.Variable(input), factory.IntegerBits(type, ulong.MaxValue)))],
                factory.Boolean(false),
                [input]
            ),
            replay,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(((RefutedOutcome)outcome).Model.Assignments[input].IntegerNumericValue, Is.EqualTo(new BigInteger(ulong.MaxValue)));
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task UnsupportedFactoriesAndDomainsFailClosed()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var foreign = new IrFactory();
        var result = await session.CheckAsync(Query(foreign, [], foreign.Boolean(false)), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));

        var text = factory.CreateVariable("text", factory.StringType);
        result = await session.CheckAsync(Query(factory, [], factory.Boolean(false), [text]), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(result.Model!.Assignments[text].Type, Is.EqualTo(factory.StringType));
    }

    [Test]
    public async Task UnsupportedOpaqueGoalsAndAssumptionsCannotContaminateLaterQueries()
    {
        var factory = new IrFactory();
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            "Unknown",
            factory.BooleanType,
            isStatic: true
        );
        var opaque = factory.PureOpaque(member, receiver: null);
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var goal = await session.CheckAsync(Query(factory, [positive], opaque), TestContext.CurrentContext.CancellationToken);

        Assert.That(goal.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));

        var assumption = await session.CheckAsync(
            Query(factory, [Assume(factory, opaque)], factory.Boolean(true)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(assumption.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));

        var kernel = new ProofKernel(session);

        Assert.That(
            await kernel.VerifyAsync(Query(factory, [positive], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            await kernel.VerifyAsync(Query(factory, [], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken),
            Is.TypeOf<RefutedOutcome>()
        );
    }

    [Test]
    public void CoreDecoderRejectsInactiveSelectorsAndDisposesEveryWrapper()
    {
        var activeBuilder = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        activeBuilder["a0"] = 2;
        var active = activeBuilder.ToImmutable();
        using var currentLabel = new CoreLabel("g-current");
        using var activeLabel = new CoreLabel("a0");
        var valid = ImmutableArray.Create(currentLabel, activeLabel);
        var result = CallableSolverSession.DecodeCore(
            valid,
            active,
            "g-current",
            new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(result.UnsatCore.Single(), Is.EqualTo(2));
        Assert.That(valid.All(label => label.IsDisposed), Is.True);
        foreach (var inactive in ImmutableArray.Create("a-inactive", "g-previous"))
        {
            using var inactiveLabel = new CoreLabel(inactive);
            using var selectedLabel = new CoreLabel("a0");
            var malformed = ImmutableArray.Create(inactiveLabel, selectedLabel);
            result = CallableSolverSession.DecodeCore(
                malformed,
                active,
                "g-current",
                new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken)
            );
            Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.MalformedResult));
            Assert.That(malformed.All(label => label.IsDisposed), Is.True);
        }
    }

    [Test]
    public async Task CachedTermsAreStillDepthValidatedBeforeAReusedCheck()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("deep", factory.BooleanType);
        IrTerm term = factory.Variable(variable);
        for (var index = 0; index < 255; index++)
        {
            term = factory.Unary(IrUnaryOperator.Not, term);
        }
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var valid = Query(factory, [], term);

        Assert.That(
            (await session.CheckAsync(valid, TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );

        var tooDeep = Query(factory, [], factory.Unary(IrUnaryOperator.Not, term));

        Assert.That(
            (await session.CheckAsync(tooDeep, TestContext.CurrentContext.CancellationToken)).FailureReason,
            Is.EqualTo(BackendFailureReason.UnsupportedEncoding)
        );
        Assert.That(
            (await session.CheckAsync(valid, TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );
    }

    [Test]
    public async Task BooleanAndConditionalTermsKeepSelectedTypedValues()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var x = factory.CreateVariable("x", factory.IntegerType);
        var condition = factory.Binary(
            IrBinaryOperator.OrElse,
            factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(flag), factory.Boolean(true)),
            factory.Unary(IrUnaryOperator.Not, factory.Variable(flag))
        );
        var arithmetic = factory.Binary(
            IrBinaryOperator.Multiply,
            factory.Unary(IrUnaryOperator.Negate, factory.Variable(x)),
            factory.Binary(IrBinaryOperator.Subtract, factory.Integer(5), factory.Variable(x))
        );
        var value = factory.Conditional(condition, arithmetic, factory.Integer(99));
        var predicate = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.LessThanOrEqual, value, factory.Integer(-6)),
            factory.Binary(IrBinaryOperator.GreaterThan, value, factory.Integer(-7))
        );
        predicate = factory.Binary(
            IrBinaryOperator.AndAlso,
            predicate,
            factory.Binary(IrBinaryOperator.GreaterThanOrEqual, value, factory.Integer(-6))
        );
        predicate = factory.Binary(
            IrBinaryOperator.AndAlso,
            predicate,
            factory.Binary(IrBinaryOperator.NotEqual, value, factory.Integer(0))
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(
            Query(factory, [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(2)))], predicate),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
    }

    [TestCase(true, 1UL)]
    [TestCase(false, ulong.MaxValue)]
    public async Task TypedConditionalCounterexamplesKeepTheActualBooleanModelAndSelectedArm(bool selected, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var value = factory.Conditional(factory.Variable(flag), factory.IntegerBits(type, 1), factory.IntegerBits(type, ulong.MaxValue));
        var query = Query(
            factory,
            [Assume(factory, Equal(factory, factory.Variable(flag), factory.Boolean(selected)))],
            Equal(factory, value, factory.IntegerBits(type, selected ? ulong.MaxValue : 1))
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());

        var model = ((RefutedOutcome)outcome).Model.Assignments;

        Assert.That(model[flag].Boolean, Is.EqualTo(selected));
        Assert.That(new IrInterpreter(factory).Evaluate(value, model).Value!.IntegerBits, Is.EqualTo(expected));
    }

    [TestCase(1U)]
    [TestCase(3U)]
    public async Task ResourceLimitsChargeSetupAndRepeatedChecksUseTheirOwnToken(uint limit)
    {
        var factory = new IrFactory();
        var query = Query(factory, [], factory.Boolean(false));
        using var limited = new CallableSolverSession(factory, new IrSmtBackendOptions(limit));
        var exhausted = await limited.CheckAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(exhausted.FailureReason, Is.EqualTo(BackendFailureReason.ResourceLimit));
        Assert.That(limited.ConsumedResourceCount, Is.EqualTo(limit));

        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        using var cancellation = new CancellationTokenSource();

        Assert.That((await session.CheckAsync(query, cancellation.Token)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        await cancellation.CancelAsync();
        var before = session.ConsumedResourceCount;

        Assert.That(
            (await session.CheckAsync(query, TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );
        Assert.That(session.ConsumedResourceCount, Is.GreaterThan(before));
    }

    [Test]
    public void WarmEncoderStillChargesEveryExplicitModelVariableVisit()
    {
        var factory = new IrFactory();
        var variables = Enumerable
            .Range(0, 10)
            .Select(index => factory.CreateVariable("v" + index, factory.BooleanType))
            .ToImmutableArray();
        var query = Query(factory, [], factory.Boolean(true), variables);
        using var context = new Context();
        using var owner = new Z3ExpressionOwner();
        var encoder = new BvEncoder(context, factory, owner);
        encoder.ValidateQuery(
            query,
            new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<SmtResourceLimitException>(
            () =>
                    encoder.ValidateQuery(
                        query,
                        new SmtQueryResourceMeter(2, TestContext.CurrentContext.CancellationToken),
                        TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [Test]
    public async Task QueuedCancellationCannotInterruptOrRetireAnotherActiveQuery()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var runner = GetRunner(session);
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var active = runner.CheckAsync(
            () =>
            {
                Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                return BackendCheckResult.Unsatisfiable([]);
            },
            TestContext.CurrentContext.CancellationToken
        );
        try
        {
            var queued = session.CheckAsync(Query(factory, [], factory.Boolean(false)), cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThatAsync(
                async () => await queued.WaitAsync(TimeSpan.FromSeconds(5), NUnit.Framework.TestContext.CurrentContext.CancellationToken),
                Throws.InstanceOf<OperationCanceledException>()
            );
        }
        finally
        {
            release.Set();
        }

        Assert.That((await active).Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(
            (await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );
    }

    [Test]
    public async Task ActiveCancellationRetiresOnlyThatSessionAndDisposalDrainsQueuedChecks()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        using var cancellation = new CancellationTokenSource();
        var runner = GetRunner(session);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = runner.CheckAsync(
            () =>
            {
                entered.SetResult();
                Assert.That(cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), Is.True);
                cancellation.Token.ThrowIfCancellationRequested();
                return BackendCheckResult.Unsatisfiable([]);
            },
            cancellation.Token
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CurrentContext.CancellationToken);
        await cancellation.CancelAsync();
        Func<Task> canceledCheck = async () => await check;

        await Assert.ThatAsync(canceledCheck, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(
            (
                await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)
            ).FailureReason,
            Is.EqualTo(BackendFailureReason.Unavailable)
        );

        await using var fresh = new CallableSolverSession(factory, new IrSmtBackendOptions());

        Assert.That(
            (await fresh.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );

        await fresh.DisposeAsync();
        Assert.That(
            (await fresh.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).FailureReason,
            Is.EqualTo(BackendFailureReason.Unavailable)
        );
    }

    [Test]
    public async Task DisposalReleasesTheSolverAndAllCachedNativeExpressionsBeforeContextTeardown()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        Assert.That(
            (
                await session.CheckAsync(
                    Query(factory, [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(2)))], factory.Boolean(false)),
                    TestContext.CurrentContext.CancellationToken
                )
            ).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable)
        );

        var solver = (Solver)
            typeof(CallableSolverSession).GetField("_solver", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var owner = (Z3ExpressionOwner)
            typeof(CallableSolverSession).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var expressions = (
            (IEnumerable<Expr>)
                typeof(Z3ExpressionOwner).GetField("_expressions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!
        ).ToImmutableArray();

        Assert.That(expressions, Is.Not.Empty);
        Assert.That(NativeObject(solver), Is.Not.EqualTo(IntPtr.Zero));
        Assert.That(expressions.All(expression => NativeObject(expression) != IntPtr.Zero), Is.True);
        session.Dispose();

        Assert.That(NativeObject(solver), Is.EqualTo(IntPtr.Zero));
        Assert.That(expressions.All(expression => NativeObject(expression) == IntPtr.Zero), Is.True);
        Assert.That(
            (
                await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)
            ).FailureReason,
            Is.EqualTo(BackendFailureReason.Unavailable)
        );
    }

    [Test]
    public async Task NativeFailureAfterAnAssertionRetiresTheSessionButKeepsNonRetiringRunnerReusable()
    {
        foreach (var candidate in ImmutableArray.Create(true, false))
        {
            using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: candidate);
            using var solver = runner.Context.MkSolver();
            var failure = await runner.CheckAsync(
                () =>
                {
                    using var predicate = runner.Context.MkTrue();
                    solver.Assert(predicate);
                    throw new InvalidOperationException("Native selector bookkeeping did not complete.");
                },
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(failure.FailureReason, Is.EqualTo(BackendFailureReason.InfrastructureFailure));
            var later = await runner.CheckAsync(
                () =>
                {
                    Assert.That(solver.Check(), Is.EqualTo(Status.SATISFIABLE));
                    return BackendCheckResult.Satisfiable(new BackendModel([]));
                },
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(later.Status, Is.EqualTo(candidate ? BackendCheckStatus.Unknown : BackendCheckStatus.Satisfiable));
            Assert.That(later.FailureReason, Is.EqualTo(candidate ? BackendFailureReason.Unavailable : BackendFailureReason.None));
        }
    }

    [Test]
    public async Task ProofOnlyQueryStillProvesUnsatAndSkipsModelExtractionOnSat()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        var unused = factory.CreateVariable("unused", factory.IntegerType);
        var eq = Equal(factory, factory.Variable(x), factory.Integer(1));
        var assumption = Assume(factory, eq);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var unsat = new VerificationQuery(
            factory,
            [assumption],
            new Goal(factory, eq, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [unused]
        )
        {
            RequireModel = false,
        };
        var sat = new VerificationQuery(
            factory,
            [assumption],
            new Goal(
                factory,
                Equal(factory, factory.Variable(x), factory.Integer(2)),
                ProofDiagnosticKind.Postcondition,
                new SourceLocationId(0)
            ),
            [unused]
        )
        {
            RequireModel = false,
        };

        var proven = await session.CheckAsync(unsat, TestContext.CurrentContext.CancellationToken);
        var incomplete = await session.CheckAsync(sat, TestContext.CurrentContext.CancellationToken);

        Assert.That(proven.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(proven.UnsatCore, Is.EqualTo(ImmutableArray.Create(0)));
        Assert.That(incomplete.Status, Is.EqualTo(BackendCheckStatus.Unknown));
        Assert.That(incomplete.FailureReason, Is.EqualTo(BackendFailureReason.Incomplete));
        Assert.That(incomplete.Model, Is.Null);
    }

    private static IntPtr NativeObject(Z3Object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return (IntPtr)
            typeof(Z3Object)
                .GetProperty("NativeObject", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
                .GetValue(value)!;
    }

    private static SmtNativeRunner GetRunner(CallableSolverSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return (SmtNativeRunner)
            typeof(CallableSolverSession).GetField("_runner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
    }

    private static Assumption Assume(IrFactory factory, IrTerm predicate)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(predicate);
        return new(factory, predicate, new LoweredJustification(factory.CreateOperation()));
    }

    private static IrTerm Equal(IrFactory factory, IrTerm left, IrTerm right)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return factory.Binary(IrBinaryOperator.Equal, left, right);
    }

    private static VerificationQuery Query(
        IrFactory factory,
        IEnumerable<Assumption> assumptions,
        IrTerm goal,
        ImmutableArray<IrVarId> variables = default
    )
    {
        ArgumentNullException.ThrowIfNull(assumptions);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(goal);
        return new(factory, assumptions, new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), variables);
    }

    [Test]
    public async Task NominalWitnessRetryDropsConflictingSmallReferenceBound()
    {
        var factory = new IrFactory();
        var firstType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "First");
        var secondType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Second");
        var first = factory.CreateVariable("first", firstType);
        var second = factory.CreateVariable("second", secondType);
        var text = factory.CreateVariable("text", factory.StringType);
        var alias = Equal(
            factory,
            factory.Cast(factory.ObjectType, factory.Variable(first)),
            factory.Cast(factory.ObjectType, factory.Variable(second))
        );
        var longText = factory.Binary(
            IrBinaryOperator.GreaterThan,
            factory.Length(factory.Variable(text)),
            factory.Integer(64)
        );
        ImmutableArray<Assumption> assumptions =
        [
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(first), factory.Null(firstType))),
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(second), factory.Null(secondType))),
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(text), factory.Null(factory.StringType))),
            Assume(factory, factory.Binary(IrBinaryOperator.OrElse, alias, longText)),
        ];
        ImmutableArray<IrVarId> variables = [first, second, text];
        var query = Query(factory, assumptions, factory.Boolean(false), variables);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(session);

        var outcome = await kernel.VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
    }

    [Test]
    public async Task NominalWitnessRetryWithoutSmallReferenceBoundRemainsUnknownWhenAliasIsRequired()
    {
        var factory = new IrFactory();
        var firstType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "First");
        var secondType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Second");
        var first = factory.CreateVariable("first", firstType);
        var second = factory.CreateVariable("second", secondType);
        var text = factory.CreateVariable("text", factory.StringType);
        var alias = Equal(
            factory,
            factory.Cast(factory.ObjectType, factory.Variable(first)),
            factory.Cast(factory.ObjectType, factory.Variable(second))
        );
        var longText = factory.Binary(
            IrBinaryOperator.GreaterThan,
            factory.Length(factory.Variable(text)),
            factory.Integer(64)
        );
        ImmutableArray<Assumption> assumptions =
        [
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(first), factory.Null(firstType))),
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(second), factory.Null(secondType))),
            Assume(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(text), factory.Null(factory.StringType))),
            Assume(factory, alias),
            Assume(factory, longText),
        ];
        ImmutableArray<IrVarId> variables = [first, second, text];
        var query = Query(factory, assumptions, factory.Boolean(false), variables);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(session);

        var outcome = await kernel.VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<UnknownOutcome>());
    }

    private sealed class CoreLabel(string name) : IDisposable
    {
        private readonly string _guarded_name = name ?? throw new System.ArgumentNullException(nameof(name));
        internal bool IsDisposed { get; private set; }

        public override string ToString()
        {
            return _guarded_name;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
