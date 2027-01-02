using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class PassiveLoopCutterTests
{
    [TestCase("input")]
    [TestCase("cast")]
    [TestCase("boolean")]
    [TestCase("array-length")]
    [TestCase("string-content")]
    [TestCase("string-length")]
    [TestCase("copy")]
    [TestCase("copy-predecessor")]
    [TestCase("copy-both-branches")]
    [TestCase("copy-one-branch")]
    [TestCase("copy-after-store")]
    [TestCase("old-input")]
    public void HeapIndependentReceiverRetainsFixedCellCut(string shape)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        PassiveParameterBinding Parameter(string name, IrTypeId type)
        {
            if (type.IsDefault)
            {
                throw new System.ArgumentOutOfRangeException(nameof(type));
            }
            ArgumentNullException.ThrowIfNull(name);
            return new(
                factory.CreateVariable(name + ":entry", type),
                factory.CreateVariable(name + ":current", type),
                factory.CreateVariable(name + ":old", type)
            );
        }
        var owner = Parameter(
            "owner",
            shape == "cast" ? factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Owner") : factory.ObjectType
        );
        var other = Parameter("other", factory.ObjectType);
        var flagType =
            shape == "array-length" ? factory.GetOrCreateSequenceType(factory.IntegerType)
            : shape is "string-content" or "string-length" ? factory.StringType
            : factory.BooleanType;
        var flag = Parameter("flag", flagType);
        var parameters = ImmutableArray.Create(subject.Parameter, owner, other, flag);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", factory.IntegerType, false);
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var headerSite = factory.CreateOperation("header");
        foreach (var parameter in parameters)
        {
            builder.Assign(entry, subject.Site, parameter.Current, factory.Variable(parameter.Entry));
            builder.Assign(entry, subject.Site, parameter.Old, factory.Variable(parameter.Entry));
        }
        builder.Goto(entry, subject.Site, header);
        builder.Branch(
            header,
            headerSite,
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(subject.Parameter.Current), factory.Integer(0)),
            body,
            exit
        );
        IrTerm receiver = factory.Variable(shape == "old-input" ? owner.Old : owner.Current);
        if (shape == "cast")
        {
            receiver = factory.Cast(factory.ObjectType, receiver);
        }
        else if (shape is "boolean" or "array-length" or "string-content" or "string-length")
        {
            var condition =
                shape == "boolean" ? factory.Variable(flag.Current)
                : shape == "string-content"
                    ? factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(flag.Current), factory.String("x"))
                : factory.Binary(IrBinaryOperator.GreaterThan, factory.Length(factory.Variable(flag.Current)), factory.Integer(0));
            receiver = factory.Conditional(condition, factory.Variable(owner.Current), factory.Variable(other.Current));
        }
        var expectedReceiver = receiver;
        if (shape is "copy" or "copy-predecessor" or "copy-both-branches")
        {
            var copy = factory.CreateVariable("copy", factory.ObjectType);
            if (shape == "copy-both-branches")
            {
                var first = builder.CreateBlock();
                var second = builder.CreateBlock();
                var join = builder.CreateBlock();
                builder.Branch(body, subject.Site, factory.Variable(flag.Current), first, second);
                builder.Assign(first, subject.Site, copy, receiver);
                builder.Goto(first, subject.Site, join);
                builder.Assign(second, subject.Site, copy, receiver);
                builder.Goto(second, subject.Site, join);
                body = join;
            }
            else
            {
                builder.Assign(body, subject.Site, copy, receiver);
                if (shape == "copy-predecessor")
                {
                    var next = builder.CreateBlock();
                    builder.Goto(body, subject.Site, next);
                    body = next;
                }
            }
            receiver = factory.Variable(copy);
        }
        if (shape == "copy-one-branch")
        {
            var assign = builder.CreateBlock();
            var join = builder.CreateBlock();
            builder.Branch(body, subject.Site, factory.Variable(flag.Current), assign, join);
            builder.Assign(assign, subject.Site, owner.Current, factory.Variable(other.Current));
            builder.Goto(assign, subject.Site, join);
            body = join;
        }
        builder.FieldStore(body, subject.Site, IrWriteRegion.Field, receiver, field, factory.Integer(2));
        if (shape == "copy-after-store")
        {
            builder.Assign(body, subject.Site, owner.Current, factory.Variable(other.Current));
        }
        builder.Assign(
            body,
            subject.Site,
            subject.Parameter.Current,
            factory.Binary(IrBinaryOperator.Subtract, factory.Variable(subject.Parameter.Current), factory.Integer(1))
        );
        builder.Goto(body, subject.Site, header);
        builder.Return(exit, subject.Site, factory.Integer(0));
        var candidate = new PassiveCallableCandidate(
            "stable-cell",
            builder.Build(),
            [.. parameters],
            subject.Result,
            [],
            [new(factory.Boolean(true), factory.Boolean(true), subject.Site)]
        );
        var unstable = shape is "copy-after-store" or "copy-one-branch";

        Assert.That(
            PassiveLoopCutter.Loops(candidate, TestContext.CurrentContext.CancellationToken).Single().Fields,
            Has.Length.EqualTo(unstable ? 0 : 1)
        );
        Assert.That(
            PassiveLoopCutter.TryCreate(candidate, out var proof, out _, out var reason, TestContext.CurrentContext.CancellationToken),
            Is.True,
            reason.ToString()
        );

        var instructions = proof!.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(
            instructions
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.Operation == headerSite && havoc.HavocKind is IrHavocKind.Memory or IrHavocKind.VariablesAndMemory),
            Is.EqualTo(unstable)
        );
        if (unstable)
        {
            return;
        }
        var cell = instructions
            .OfType<IrWriteInstruction>()
            .Single(write =>
                factory.GetOperationInfo(write.Operation).Description is { } id
                && factory.GetString(id).StartsWith("LoopCell@", StringComparison.Ordinal)
            );

        Assert.That(cell.Target!.Id, Is.EqualTo(expectedReceiver.Id));
    }

    [TestCase(IrHavocKind.Memory)]
    [TestCase(IrHavocKind.VariablesAndMemory)]
    public void MemoryHavocRequiresWholeMemoryHeaderCut(IrHavocKind kind)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var headerSite = factory.CreateOperation("header");
        var bodySite = factory.CreateOperation("body");
        var dummy = factory.CreateVariable("unused", factory.IntegerType);
        builder.Assign(entry, subject.Site, subject.Parameter.Current, factory.Variable(subject.Parameter.Entry));
        builder.Goto(entry, subject.Site, header);
        builder.Branch(
            header,
            headerSite,
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(subject.Parameter.Current), factory.Integer(0)),
            body,
            exit
        );
        if (kind == IrHavocKind.Memory)
        {
            builder.Havoc(body, bodySite, kind, IrHavocOrigin.Approximation);
        }
        else
        {
            builder.Havoc(body, bodySite, kind, IrHavocOrigin.Approximation, dummy);
        }
        builder.Assign(
            body,
            subject.Site,
            subject.Parameter.Current,
            factory.Binary(IrBinaryOperator.Subtract, factory.Variable(subject.Parameter.Current), factory.Integer(1))
        );
        builder.Goto(body, subject.Site, header);
        builder.Return(exit, subject.Site, factory.Integer(0));

        Assert.That(
            PassiveLoopCutter.TryCreate(
                subject.Candidate(factory.Boolean(true)),
                out var proof,
                out _,
                out var reason,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );
        Assert.That(
            proof!
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.Operation == headerSite && havoc.HavocKind == IrHavocKind.VariablesAndMemory),
            Is.True
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangingHeapReceiverCannotPreserveAnotherObjectsEntryField(bool conditional)
    {
        var (candidate, inputs, headerSite) = ChangingHeapReceiverCandidate(conditional);
        var actual = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, inputs, maximumSteps: 128);

        Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(actual.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(2)));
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

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<RefutedOutcome>()
        );
        Assert.That(
            PassiveLoopCutter.TryCreate(candidate, out var proof, out _, out reason, TestContext.CurrentContext.CancellationToken),
            Is.True,
            reason.ToString()
        );
        Assert.That(
            proof!
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.Operation == headerSite && havoc.HavocKind is IrHavocKind.Memory or IrHavocKind.VariablesAndMemory),
            Is.True
        );
        Assert.That(PassiveLoopCutter.Loops(candidate, TestContext.CurrentContext.CancellationToken).Single().Fields, Is.Empty);
    }

    internal static (
        PassiveCallableCandidate Candidate,
        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs,
        OperationId HeaderSite
    ) ChangingHeapReceiverCandidate(bool conditional)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        PassiveParameterBinding Parameter(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            return new(
                factory.CreateVariable(name + ":entry", factory.ObjectType),
                factory.CreateVariable(name + ":current", factory.ObjectType),
                factory.CreateVariable(name + ":old", factory.ObjectType)
            );
        }
        var a = Parameter("a");
        var b = Parameter("b");
        var c = Parameter("c");
        var value = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", factory.IntegerType, false);
        var selector = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            conditional ? "field:Flag" : "field:Next",
            conditional ? factory.BooleanType : factory.ObjectType,
            false
        );
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var headerSite = factory.CreateOperation("header");
        foreach (var parameter in ImmutableArray.Create(a, b, c, subject.Parameter))
        {
            builder.Assign(entry, subject.Site, parameter.Current, factory.Variable(parameter.Entry));
            builder.Assign(entry, subject.Site, parameter.Old, factory.Variable(parameter.Entry));
        }
        builder.FieldStore(
            entry,
            subject.Site,
            IrWriteRegion.Field,
            factory.Variable(a.Current),
            selector,
            conditional ? factory.Boolean(false) : factory.Variable(b.Current)
        );
        foreach (var parameter in ImmutableArray.Create(b, c))
        {
            builder.FieldStore(entry, subject.Site, IrWriteRegion.Field, factory.Variable(parameter.Current), value, factory.Integer(0));
        }
        builder.Goto(entry, subject.Site, header);
        builder.Branch(
            header,
            headerSite,
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(subject.Parameter.Current), factory.Integer(0)),
            body,
            exit
        );
        var selected = factory.PureOpaque(selector, factory.Variable(a.Current));
        var receiver = conditional ? factory.Conditional(selected, factory.Variable(c.Current), factory.Variable(b.Current)) : selected;
        builder.FieldStore(body, subject.Site, IrWriteRegion.Field, receiver, value, factory.Integer(2));
        builder.FieldStore(
            body,
            subject.Site,
            IrWriteRegion.Field,
            factory.Variable(a.Current),
            selector,
            conditional ? factory.Boolean(true) : factory.Variable(c.Current)
        );
        builder.Assign(
            body,
            subject.Site,
            subject.Parameter.Current,
            factory.Binary(IrBinaryOperator.Subtract, factory.Variable(subject.Parameter.Current), factory.Integer(1))
        );
        builder.Goto(body, subject.Site, header);
        builder.Return(exit, subject.Site, factory.PureOpaque(value, factory.Variable(c.Current)));
        var requires = ImmutableArray.CreateBuilder<PassiveContractClause>();
        foreach (var parameter in ImmutableArray.Create(a, b, c))
        {
            requires.Add(
                new(
                    factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(parameter.Entry), factory.Null(factory.ObjectType)),
                    factory.Boolean(true),
                    subject.Site
                )
            );
        }
        foreach (var pair in ImmutableArray.Create((a, b), (a, c), (b, c)))
        {
            requires.Add(
                new(
                    factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(pair.Item1.Entry), factory.Variable(pair.Item2.Entry)),
                    factory.Boolean(true),
                    subject.Site
                )
            );
        }
        requires.Add(
            new(
                factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Parameter.Entry), factory.Integer(2)),
                factory.Boolean(true),
                subject.Site
            )
        );
        var candidate = new PassiveCallableCandidate(
            "changing-heap-receiver",
            builder.Build(),
            [a, b, c, subject.Parameter],
            subject.Result,
            requires.ToImmutable(),
            [
                new(
                    factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Result), factory.Integer(0)),
                    factory.Boolean(true),
                    subject.Site
                ),
            ]
        );
        return (
            candidate,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                    a.Entry,
                    factory.CreateReferenceValue(factory.ObjectType, new IrObjectState())
                )
                .SetItem(b.Entry, factory.CreateReferenceValue(factory.ObjectType, new IrObjectState()))
                .SetItem(c.Entry, factory.CreateReferenceValue(factory.ObjectType, new IrObjectState()))
                .SetItem(subject.Parameter.Entry, factory.CreateIntegerValue(2)),
            headerSite
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExceptionLoopRouterCannotRetainEntryHeapAfterSkippedStores(bool array)
    {
        var (candidate, inputs) = ExceptionLoopHeapCandidate(array);
        var execution = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, inputs, maximumSteps: 128);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(2)));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            PassiveLoopCutter.TryCreate(candidate, out var proof, out _, out var cutReason, TestContext.CurrentContext.CancellationToken),
            Is.True,
            cutReason.ToString()
        );
        Assert.That(
            proof!
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.HavocKind == IrHavocKind.VariablesAndMemory),
            Is.True
        );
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

    internal static (
        PassiveCallableCandidate Candidate,
        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs
    ) ExceptionLoopHeapCandidate(bool array)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var builder = subject.Builder;
        var ownerType = array ? factory.GetOrCreateSequenceType(factory.IntegerType) : factory.ObjectType;
        var owner = new PassiveParameterBinding(
            factory.CreateVariable("owner:entry", ownerType),
            factory.CreateVariable("owner:current", ownerType),
            factory.CreateVariable("owner:old", ownerType)
        );
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", factory.IntegerType, false);
        var entry = builder.CreateBlock();
        var header = builder.CreateBlock();
        var body = builder.CreateBlock();
        var exit = builder.CreateBlock();
        void Store(IrBlockId block, int value)
        {
            if (block.IsDefault)
            {
                throw new System.ArgumentOutOfRangeException(nameof(block));
            }
            if (array)
            {
                builder.ElementStore(block, subject.Site, factory.Variable(owner.Current), factory.Integer(0), factory.Integer(value));
            }
            else
            {
                builder.FieldStore(
                    block,
                    subject.Site,
                    IrWriteRegion.Field,
                    factory.Variable(owner.Current),
                    field,
                    factory.Integer(value)
                );
            }
        }
        foreach (var parameter in ImmutableArray.Create(owner, subject.Parameter))
        {
            builder.Assign(entry, subject.Site, parameter.Current, factory.Variable(parameter.Entry));
            builder.Assign(entry, subject.Site, parameter.Old, factory.Variable(parameter.Entry));
        }
        Store(entry, 0);
        builder.Goto(entry, subject.Site, header);
        builder.Branch(
            header,
            subject.Site,
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(subject.Parameter.Current), factory.Integer(0)),
            body,
            exit
        );
        Store(body, 2);
        builder.Assign(
            body,
            subject.Site,
            subject.Parameter.Current,
            factory.Binary(IrBinaryOperator.Subtract, factory.Variable(subject.Parameter.Current), factory.Integer(1))
        );
        builder.Throw(body, subject.Site, IrExceptionKind.Overflow, header);
        builder.Return(
            exit,
            subject.Site,
            array
                ? factory.SequenceAccess(factory.Variable(owner.Current), factory.Integer(0))
                : factory.PureOpaque(field, factory.Variable(owner.Current))
        );
        var requires = ImmutableArray.CreateBuilder<PassiveContractClause>();
        requires.Add(
            new(
                factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(owner.Entry), factory.Null(ownerType)),
                factory.Boolean(true),
                subject.Site
            )
        );
        requires.Add(
            new(
                factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Parameter.Entry), factory.Integer(2)),
                factory.Boolean(true),
                subject.Site
            )
        );
        if (array)
        {
            requires.Add(
                new(
                    factory.Binary(IrBinaryOperator.Equal, factory.Length(factory.Variable(owner.Entry)), factory.Integer(1)),
                    factory.Boolean(true),
                    subject.Site
                )
            );
        }
        var candidate = new PassiveCallableCandidate(
            "exception-loop-heap",
            builder.Build(),
            [owner, subject.Parameter],
            subject.Result,
            requires.ToImmutable(),
            [
                new(
                    factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Result), factory.Integer(0)),
                    factory.Boolean(true),
                    subject.Site
                ),
            ]
        );
        return (
            candidate,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                    owner.Entry,
                    array
                        ? factory.CreateSequenceValue(ownerType, [factory.CreateIntegerValue(0)])
                        : factory.CreateReferenceValue(ownerType, new IrObjectState())
                )
                .SetItem(subject.Parameter.Entry, factory.CreateIntegerValue(2))
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LoopCannotModifyCanonicalImmutableRoles(bool old)
    {
        var factory = new IrFactory();
        var binding = new PassiveParameterBinding(
            factory.CreateVariable("entry", factory.IntegerType),
            factory.CreateVariable("current", factory.IntegerType),
            factory.CreateVariable("old", factory.IntegerType)
        );
        var result = factory.CreateVariable("result", factory.IntegerType);
        var site = factory.CreateOperation("loop");
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var loop = builder.CreateBlock();
        builder.Assign(entry, site, binding.Old, factory.Variable(binding.Entry));
        builder.Goto(entry, site, loop);
        builder.Assign(loop, site, old ? binding.Old : binding.Entry, factory.Integer(factory.IntegerType, 0));
        builder.Goto(loop, site, loop);
        var candidate = new PassiveCallableCandidate(
            "owned",
            builder.Build(),
            [binding],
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

    [Test]
    public void IrreducibleMultipleEntryLoopRemainsClosed()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var site = factory.CreateOperation("irreducible");
        var entry = builder.CreateBlock();
        var first = builder.CreateBlock();
        var second = builder.CreateBlock();
        builder.Branch(entry, site, factory.Boolean(true), first, second);
        builder.Goto(first, site, second);
        builder.Goto(second, site, first);
        var candidate = new PassiveCallableCandidate(
            "owned",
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
        Assert.That(reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public void UnsupportedLoopInstructionStaysUnenrolledRatherThanBudgetLimited()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var site = factory.CreateOperation("unsupported-loop");
        var entry = builder.CreateBlock();
        builder.Assert(entry, site, factory.Boolean(true));
        builder.Goto(entry, site, entry);
        var candidate = new PassiveCallableCandidate(
            "owned",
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
        Assert.That(reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task ExpansionStopsAtTheExistingConstructionBoundAndHonorsCancellation()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var site = factory.CreateOperation("large-loop");
        var blocks = Enumerable.Range(0, 1000).Select(_ => builder.CreateBlock()).ToImmutableArray();
        for (var ordinal = 0; ordinal < blocks.Length; ordinal++)
        {
            builder.Goto(blocks[ordinal], site, blocks[(ordinal + 1) % blocks.Length]);
        }
        var candidate = new PassiveCallableCandidate(
            "owned",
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

    [Test]
    public async Task NestedSharedStorageNeverProvesTheEntryValueIsUnchanged()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Requires(x == 0); Contract.Ensures(Contract.Result<int>() == Contract.Old(x));
                for (int i = 0; i < 3; i++) { for (int j = 0; j < 3; j++) x++; } return x;
            } }
            """
        );

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.SolverIncomplete));
    }

    [Test]
    public async Task LegalPrologueFilterOutsideLoopKeepsUsedConditionalProvenance()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x, int y) {
                Contract.Assume(y > 0); Contract.Ensures(Contract.Result<int>() > 0);
                while (x < 3) x++; return y;
            } }
            """
        );

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(result.BodyAssumptions, Has.Length.EqualTo(1));
        Assert.That(plan!.EntryQuery().Assumptions.Select(assumption => assumption.Justification), Is.All.TypeOf<LoweredJustification>());
    }

    [Test]
    public async Task EnteringReceiverRetainsFixedCellAndProvesOtherFieldPreserved()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public sealed class Holder { public Holder Next; public int Value; }
            public static class Subject {
                public static int Target(Holder h) {
                    Contract.Requires(h != null && h.Next != null && h.Next != h && h.Value == 7);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    var next = h.Next;
                    for (var i = 0; i < 2; i++) { next.Value = 2; }
                    return h.Value;
                }
            }
            """
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!;

        Assert.That(
            PassiveLoopCutter.Loops(candidate, TestContext.CurrentContext.CancellationToken).Single().Fields,
            Has.Length.EqualTo(1)
        );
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
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task InLoopFieldReadReceiverDoesNotRetainCellOrProveWrittenField()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public sealed class Holder { public Holder Next; public int Value; }
            public static class Subject {
                public static int Target(Holder h) {
                    Contract.Requires(h != null && h.Next != null && h.Next != h && h.Value == 7);
                    Contract.Ensures(Contract.Result<int>() == 2);
                    for (var i = 0; i < 2; i++) { h.Next.Value = 2; }
                    return h.Next.Value;
                }
            }
            """
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!;

        Assert.That(
            PassiveLoopCutter.Loops(candidate, TestContext.CurrentContext.CancellationToken).Single().Fields,
            Is.Empty
        );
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
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
    }

    [TestCase("input")]
    [TestCase("approximation-read")]
    [TestCase("approximation-overwritten")]
    public async Task OriginalLoopHavocRetainsEntryIdentityAndApproximationReadRules(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var counter = factory.CreateVariable("counter", factory.IntegerType);
        var entry = subject.Builder.CreateBlock();
        var header = subject.Builder.CreateBlock();
        var body = subject.Builder.CreateBlock();
        var end = subject.Builder.CreateBlock();
        subject.Builder.Assign(entry, subject.Site, subject.Parameter.Old, factory.Variable(subject.Parameter.Entry));
        subject.Builder.Assign(entry, subject.Site, counter, factory.Integer(0));
        subject.Builder.Goto(entry, subject.Site, header);
        subject.Builder.Branch(
            header,
            subject.Site,
            factory.Binary(IrBinaryOperator.LessThan, factory.Variable(counter), factory.Integer(2)),
            body,
            end
        );
        subject.Builder.Havoc(
            body,
            subject.Site,
            IrHavocKind.Variables,
            kind == "input" ? IrHavocOrigin.Input : IrHavocOrigin.Approximation,
            subject.Parameter.Current
        );
        if (kind == "approximation-overwritten")
        {
            subject.Builder.Assign(body, subject.Site, subject.Parameter.Current, factory.Integer(1));
        }
        subject.Builder.Assign(
            body,
            subject.Site,
            counter,
            factory.Binary(IrBinaryOperator.Add, factory.Variable(counter), factory.Integer(1))
        );
        subject.Builder.Goto(body, subject.Site, header);
        subject.Builder.Return(end, subject.Site, factory.Variable(subject.Parameter.Current));
        var candidate = subject.Candidate(
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Result), factory.Integer(0)),
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(subject.Parameter.Entry), factory.Integer(1))
        );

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
        var outcome = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);
        if (kind == "approximation-read")
        {
            Assert.That(outcome.Outcome, Is.TypeOf<UnknownOutcome>());
            Assert.That(outcome.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
        else
        {
            Assert.That(outcome.Outcome, Is.TypeOf<RefutedOutcome>());
            Assert.That(outcome.EntryModel.Single().Value.IntegerNumericValue, Is.EqualTo(System.Numerics.BigInteger.One));
        }
    }
}
