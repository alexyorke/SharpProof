using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PassiveExceptionLoopTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task RouterPreservesExceptionsReplacedBySkippedIterations(bool allowDivision)
    {
        var candidate = ChangingPendingExceptionCandidate();
        var actual = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, maximumSteps: 128);

        Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(actual.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));

        var replacementSite = candidate
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Last()
            .Operation;

        Assert.That(actual.Exception.Site, Is.EqualTo(replacementSite));
        Assert.That(actual.ConsumedApproximation, Is.False);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var allowedBuilder = System.Collections.Immutable.ImmutableHashSet.Create(IrExceptionKind.Overflow).ToBuilder();
        if (allowDivision)
        {
            allowedBuilder.Add(IrExceptionKind.DivideByZero);
        }
        var allowed = allowedBuilder.ToImmutable();
        var result = await solver.VerifyExceptionsAsync(allowed, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, allowDivision ? Is.TypeOf<ProvenOutcome>() : Is.TypeOf<RefutedOutcome>());
        if (!allowDivision)
        {
            Assert.That(result.ExceptionWitness!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
            Assert.That(result.ExceptionWitness.Site, Is.EqualTo(replacementSite));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RouterPreservesOriginalExplicitThrowSites(bool allowReplacement)
    {
        var candidate = ChangingPendingExceptionCandidate(explicitThrows: true);
        var sites = candidate
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Select(thrown => thrown.Operation)
            .ToImmutableArray();
        var actual = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, maximumSteps: 128);

        Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(actual.Exception!.Kind, Is.EqualTo(IrExceptionKind.Explicit));
        Assert.That(actual.Exception.Site, Is.EqualTo(sites[1]));
        Assert.That(actual.ConsumedApproximation, Is.False);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyExceptionsAsync(
            System.Collections.Immutable.ImmutableHashSet<IrExceptionKind>.Empty,
            allowedSite: site =>
                site.IsDefault
                    ? throw new System.ArgumentOutOfRangeException(nameof(site))
                    : (site == sites[0] || allowReplacement && site == sites[1]),
            exactSite: _ => true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, allowReplacement ? Is.TypeOf<ProvenOutcome>() : Is.TypeOf<RefutedOutcome>());
        if (!allowReplacement)
        {
            Assert.That(result.ExceptionWitness!.Site, Is.EqualTo(sites[1]));
        }
    }

    [Test]
    public void PendingSummariesUseOnlyOriginalThrowsAndNeverWitnessSearch()
    {
        var candidate = ChangingPendingExceptionCandidate();
        var originalThrows = candidate
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .ToImmutableArray();

        Assert.That(
            PassiveLoopCutter.TryCreate(
                candidate,
                out var proof,
                out var search,
                out var reason,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );
        Assert.That(proof!.PendingThrows, Is.Not.Empty);

        var proofHavocs = proof
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .Select(havoc => havoc.Id)
            .ToImmutableHashSet();

        Assert.That(proof.PendingThrows.Keys.All(proofHavocs.Contains), Is.True);
        Assert.That(
            proof
                .PendingThrows.Values.SelectMany(throws => throws)
                .All(thrown =>
                    originalThrows.Any(original =>
                        original is null ? throw new System.ArgumentNullException(nameof(original)) : (ReferenceEquals(original, thrown))
                    )
                ),
            Is.True
        );
        Assert.That(search!.PendingThrows, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NormalBackedgeCanCarryAReplacementExceptionToTheExit(bool allowDivision)
    {
        var candidate = ChangingPendingExceptionCandidate(viaJoin: true);
        var cancellation = TestContext.CurrentContext.CancellationToken;
        Assert.That(PassiveLoopCutter.Loops(candidate, cancellation), Is.Empty);
        Assert.That(PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var reason, cancellationToken: cancellation),
            Is.True, reason.ToString());
        using var solver = new PassiveCallableSolver(plan!);
        var allowed = ImmutableHashSet.Create(IrExceptionKind.Overflow);
        if (allowDivision)
        { allowed = allowed.Add(IrExceptionKind.DivideByZero); }
        var result = await solver.VerifyExceptionsAsync(allowed, cancellationToken: cancellation);
        Assert.That(result.Outcome, allowDivision ? Is.TypeOf<ProvenOutcome>() : Is.TypeOf<RefutedOutcome>());
        if (!allowDivision)
        { Assert.That(result.ExceptionWitness!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero)); }
    }

    internal static PassiveCallableCandidate ChangingPendingExceptionCandidate(bool explicitThrows = false, bool viaJoin = false)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        var count = factory.CreateVariable("count", factory.IntegerType);
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var incoming = viaJoin ? builder.CreateBlock() : header;
        var replacement = viaJoin ? builder.CreateBlock() : header;
        builder.Assign(entry, subject.Site, count, factory.Integer(0));
        builder.Throw(
            entry,
            factory.CreateOperation("incoming-overflow"),
            explicitThrows ? IrExceptionKind.Explicit : IrExceptionKind.Overflow,
            incoming
        );
        builder.Branch(
            header,
            subject.Site,
            factory.Binary(IrBinaryOperator.LessThan, factory.Variable(count), factory.Integer(2)),
            body,
            exit
        );
        builder.Assign(body, subject.Site, count, factory.Binary(IrBinaryOperator.Add, factory.Variable(count), factory.Integer(1)));
        builder.Throw(
            body,
            factory.CreateOperation("replacement-division"),
            explicitThrows ? IrExceptionKind.Explicit : IrExceptionKind.DivideByZero,
            replacement
        );
        if (viaJoin)
        {
            builder.Goto(incoming, subject.Site, header);
            builder.Goto(replacement, subject.Site, header);
        }
        builder.ExceptionalExit(exit, subject.Site);
        return subject.Candidate(factory.Boolean(true));
    }

    [TestCase("call", true)]
    [TestCase("memory", true)]
    [TestCase("variables-memory", true)]
    [TestCase("variables", false)]
    [TestCase("scalar", false)]
    [TestCase("parameter", true)]
    [TestCase("unknown", true)]
    public void RouterHeapForgettingTracksSkippedEffects(string effect, bool forgetsHeap)
    {
        ArgumentNullException.ThrowIfNull(effect);

        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var routerSite = factory.CreateOperation("external-entry");
        var bodySite = factory.CreateOperation("body");
        var local = factory.CreateVariable("unused", factory.IntegerType);
        builder.Goto(entry, routerSite, header);
        builder.Branch(header, bodySite, factory.Boolean(true), exit, body);
        switch (effect)
        {
            case "call":
                var member = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "Opaque", factory.IntegerType, true);
                builder.Call(body, bodySite, null, member, null);
                break;
            case "memory":
                builder.Havoc(body, bodySite, IrHavocKind.Memory, IrHavocOrigin.Approximation);
                break;
            case "variables-memory":
            case "variables":
                builder.Havoc(
                    body,
                    bodySite,
                    effect == "variables-memory" ? IrHavocKind.VariablesAndMemory : IrHavocKind.Variables,
                    IrHavocOrigin.Approximation,
                    local
                );
                break;
            case "parameter":
            case "unknown":
                builder.Write(body, bodySite, effect == "parameter" ? IrWriteRegion.Parameter : IrWriteRegion.Unknown);
                break;
            default:
                builder.Assign(body, bodySite, local, factory.Integer(1));
                break;
        }
        builder.Throw(body, bodySite, IrExceptionKind.Overflow, header);
        builder.Return(exit, bodySite, factory.Integer(0));

        Assert.That(
            PassiveLoopCutter.TryCreate(
                subject.Candidate(factory.Boolean(true)),
                out var proof,
                out var search,
                out var reason,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        var routerHavoc = proof!
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Single(havoc => havoc.Operation == routerSite);

        Assert.That(routerHavoc.HavocKind, Is.EqualTo(forgetsHeap ? IrHavocKind.VariablesAndMemory : IrHavocKind.Variables));
        Assert.That(routerHavoc.Origin, Is.EqualTo(IrHavocOrigin.Approximation));
        Assert.That(
            search!
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.Operation == routerSite),
            Is.False
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MultipleEntryExceptionComponentKeepsItsFiniteNormalPath(bool feasibility)
    {
        var candidate = MultipleEntryCandidate();
        var actual = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program);

        Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(actual.ReturnValue!.IntegerNumericValue, Is.EqualTo(System.Numerics.BigInteger.One));
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        if (feasibility)
        {
            Assert.That(
                (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
                Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
            );
        }
        else
        {
            Assert.That(
                (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
                Is.TypeOf<RefutedOutcome>()
            );
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RoutersKeepOriginalOwnershipAndCanonicalProjection(bool insideEntry)
    {
        var candidate = MultipleEntryCandidate(insideEntry, unusedInput: true);
        var originalInstructions = candidate.Program.Blocks.Sum(block => block.Instructions.Length);

        Assert.That(
            PassiveLoopCutter.TryCreate(
                candidate,
                out var proof,
                out var search,
                out var reason,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );
        Assert.That(candidate.Program.Blocks.Sum(block => block.Instructions.Length), Is.EqualTo(originalInstructions));
        Assert.That(search!.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrHavocInstruction>(), Is.Empty);

        var havocs = proof!.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrHavocInstruction>().ToImmutableArray();

        Assert.That(havocs, Has.Length.EqualTo(insideEntry ? 1 : 2));
        Assert.That(havocs.Select(havoc => havoc.Origin), Is.All.EqualTo(IrHavocOrigin.Approximation));
        Assert.That(
            havocs
                .SelectMany(havoc => havoc.Variables)
                .Intersect(
                    candidate.Parameters.SelectMany(parameter =>
                        (
                            (parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault)
                                ? throw new System.ArgumentException("Value must be initialized.", nameof(parameter))
                                : (ImmutableArray.Create(parameter.Entry, parameter.Old))
                        )
                    )
                ),
            Is.Empty
        );
        Assert.That(
            proof.Program.Blocks.SelectMany(block => block.Instructions).Select(instruction => instruction.Operation),
            Is.All.EqualTo(candidate.Ensures[0].Operation)
        );
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        var query = plan!.EnsuresQuery(0);

        Assert.That(query.Assumptions.Select(assumption => assumption.Justification), Is.All.TypeOf<LoweredJustification>());
        Assert.That(
            query.Assumptions.Select(assumption => assumption.Justification).Distinct().Count(),
            Is.EqualTo(query.Assumptions.Length)
        );

        using var solver = new PassiveCallableSolver(plan);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.EntryModel.Keys, Is.EqualTo(ImmutableArray.Create(candidate.Parameters[0].Entry)));
        Assert.That(result.EntryModel.Values.Single().IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(3)));
        Assert.That(result.BodyAssumptions, Is.Empty);
    }

    [TestCase("old")]
    [TestCase("unbound")]
    [TestCase("naked-exit")]
    public void RouterDoesNotRepairMissingImmutableStateOrPendingThrow(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var factory = new IrFactory();
        var parameter = new PassiveParameterBinding(
            factory.CreateVariable("entry", factory.IntegerType),
            factory.CreateVariable("current", factory.IntegerType),
            factory.CreateVariable("old", factory.IntegerType)
        );
        var unbound = factory.CreateVariable("unbound", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var site = factory.CreateOperation("malformed-original");
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var first = builder.CreateBlock();
        var second = builder.CreateBlock();
        var end = builder.CreateBlock();
        builder.Goto(entry, site, first);
        builder.Branch(first, site, factory.Boolean(true), end, second);
        builder.Throw(second, site, IrExceptionKind.Overflow, first);
        if (kind == "naked-exit")
        {
            builder.ExceptionalExit(end, site);
        }
        else
        {
            builder.Return(end, site, factory.Variable(kind == "old" ? parameter.Old : unbound));
        }
        var candidate = new PassiveCallableCandidate(
            "malformed",
            builder.Build(),
            [parameter],
            result,
            [],
            [new(factory.Boolean(false), factory.Boolean(true), site)]
        );

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out _,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.False
        );
        Assert.That(reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase(-1)]
    [TestCase(0)]
    public async Task ExceptionComponentKeepsBothNormalExitsAndChangedStorage(int input)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        var entry = builder.CreateBlock();
        var first = builder.CreateBlock();
        var second = builder.CreateBlock();
        var thrown = builder.CreateBlock();
        var zero = builder.CreateBlock();
        var one = builder.CreateBlock();
        builder.Assign(entry, subject.Site, subject.Parameter.Old, factory.Variable(subject.Parameter.Entry));
        builder.Branch(entry, subject.Site, factory.Boolean(true), first, second);
        builder.Assign(
            first,
            subject.Site,
            subject.Parameter.Current,
            factory.Binary(IrBinaryOperator.Add, factory.Variable(subject.Parameter.Current), factory.Integer(1))
        );
        builder.Branch(
            first,
            subject.Site,
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Parameter.Current), factory.Integer(0)),
            zero,
            second
        );
        builder.Branch(
            second,
            subject.Site,
            factory.Binary(IrBinaryOperator.LessThan, factory.Variable(subject.Parameter.Current), factory.Integer(2)),
            one,
            thrown
        );
        builder.Assign(thrown, subject.Site, subject.Parameter.Current, factory.Integer(0));
        builder.Throw(thrown, subject.Site, IrExceptionKind.Overflow, first);
        builder.Return(zero, subject.Site, factory.Variable(subject.Parameter.Current));
        builder.Return(one, subject.Site, factory.Variable(subject.Parameter.Current));
        var candidate = subject.Candidate(
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Result), factory.Variable(subject.Parameter.Old)),
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Parameter.Entry), factory.Integer(input))
        );
        var value = factory.CreateIntegerValue(factory.IntegerType, input);
        var actual = new IrProgramInterpreter(factory).Execute(
            candidate.Program,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(subject.Parameter.Entry, value)
                .SetItem(subject.Parameter.Current, value)
        );

        Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(actual.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(input + 1)));
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<RefutedOutcome>()
        );
    }

    [TestCase("assume")]
    [TestCase("entry")]
    [TestCase("old")]
    public void ExceptionComponentKeepsCyclicFiltersAndImmutableWritesClosed(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var subject = new PassiveCallableVcTests.ScalarSubject();
        var block = subject.Builder.CreateBlock();
        if (kind == "assume")
        {
            subject.Builder.Assume(block, subject.Site, subject.Factory.Boolean(true));
        }
        else
        {
            subject.Builder.Assign(
                block,
                subject.Site,
                kind == "entry" ? subject.Parameter.Entry : subject.Parameter.Old,
                subject.Factory.Integer(0)
            );
        }
        subject.Builder.Throw(block, subject.Site, IrExceptionKind.Overflow, block);

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                subject.Candidate(subject.Factory.Boolean(false)),
                out _,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.False
        );
        Assert.That(reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task RepeatedExternalRoutersStopBeforeUnboundedGraphGrowth()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var site = factory.CreateOperation("router-bound");
        var entries = Enumerable.Range(0, 1100).Select(_ => builder.CreateBlock()).ToImmutableArray();
        var first = builder.CreateBlock();
        var second = builder.CreateBlock();
        var end = builder.CreateBlock();
        for (var ordinal = 0; ordinal < entries.Length - 1; ordinal++)
        {
            builder.Branch(entries[ordinal], site, factory.Boolean(false), first, entries[ordinal + 1]);
        }
        builder.Goto(entries[^1], site, first);
        builder.Branch(first, site, factory.Boolean(true), end, second);
        builder.Throw(second, site, IrExceptionKind.Overflow, first);
        builder.Return(end, site);
        var candidate = new PassiveCallableCandidate(
            "bounded",
            builder.Build(),
            [],
            null,
            [],
            [new(factory.Boolean(false), factory.Boolean(true), site)]
        );

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out _,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.False
        );
        Assert.That(reason, Is.EqualTo(WorkerClaimReason.ResourceLimit));

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.Throws<OperationCanceledException>(
            new Action(() => PassiveCallableVcBuilder.TryBuild(candidate, out _, out _, cancellation.Token))
        );
    }

    internal static PassiveCallableCandidate MultipleEntryCandidate(bool insideEntry = false, bool unusedInput = false)
    {
        var factory = new IrFactory();
        var result = factory.CreateVariable("result", factory.IntegerType);
        var site = factory.CreateOperation("multi-entry-original");
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("E");
        var first = builder.CreateBlock("A");
        var second = builder.CreateBlock("B");
        var thrown = builder.CreateBlock("T");
        var returned = builder.CreateBlock("R");
        if (insideEntry)
        {
            builder.SetEntry(first);
        }
        builder.Branch(entry, site, factory.Boolean(true), first, second);
        builder.Goto(first, site, second);
        builder.Branch(second, site, factory.Boolean(true), returned, thrown);
        builder.Throw(thrown, site, IrExceptionKind.DivideByZero, first);
        builder.Return(returned, site, factory.Integer(1));
        if (unusedInput)
        {
            var parameter = new PassiveParameterBinding(
                factory.CreateVariable("unused-entry", factory.IntegerType),
                factory.CreateVariable("unused-current", factory.IntegerType),
                factory.CreateVariable("unused-old", factory.IntegerType)
            );
            return new(
                "multi-entry",
                builder.Build(),
                [parameter],
                result,
                [
                    new(
                        factory.Binary(IrBinaryOperator.Equal, factory.Variable(parameter.Entry), factory.Integer(3)),
                        factory.Boolean(true),
                        site
                    ),
                ],
                [new(factory.Boolean(false), factory.Boolean(true), site)]
            );
        }
        return new("multi-entry", builder.Build(), [], result, [], [new(factory.Boolean(false), factory.Boolean(true), site)]);
    }
}
