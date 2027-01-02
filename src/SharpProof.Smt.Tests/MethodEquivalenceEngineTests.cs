using System.Collections.Immutable;

namespace SharpProof.Smt.Test;

[TestFixture]
internal sealed class MethodEquivalenceEngineTests
{
    private static readonly IrSmtBackendOptions Options = new(100_000);

    [Test]
    public async Task ExplicitThrowVsSpecificExceptionIsRefutedWhenBothHaveExplicitThrows()
    {
        var left = BuildBranchThrowInput(
            firstConditionValue: 0,
            firstKind: IrExceptionKind.Explicit,
            secondConditionValue: 1,
            secondKind: IrExceptionKind.DivideByZero);
        var right = BuildBranchThrowInput(
            firstConditionValue: 0,
            firstKind: IrExceptionKind.DivideByZero,
            secondConditionValue: 1,
            secondKind: IrExceptionKind.Explicit);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.NotEquivalent));
            Assert.That(result.UnknownReason, Is.Null);
            Assert.That(result.Inputs[0].IntegerBits, Is.AnyOf(0L, 1L));
            Assert.That(result.LeftOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Exception));
            Assert.That(result.RightOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Exception));
            Assert.That(result.LeftOutcome?.ExceptionKind, Is.Not.EqualTo(result.RightOutcome?.ExceptionKind));
        }
    }

    [Test]
    public async Task DeadExplicitThrowWithDifferentSpecificExceptionsIsRefuted()
    {
        var left = BuildDeadExplicitThrowInput(IrExceptionKind.DivideByZero);
        var right = BuildDeadExplicitThrowInput(IrExceptionKind.Overflow);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.NotEquivalent));
            Assert.That(result.LeftOutcome?.ExceptionKind, Is.EqualTo(IrExceptionKind.DivideByZero));
            Assert.That(result.RightOutcome?.ExceptionKind, Is.EqualTo(IrExceptionKind.Overflow));
        }
    }

    [Test]
    public async Task BothReachableExplicitThrowsRemainUnknown()
    {
        var left = BuildBranchThrowInput(
            firstConditionValue: 0,
            firstKind: IrExceptionKind.Explicit,
            secondConditionValue: null,
            secondKind: null);
        var right = BuildBranchThrowInput(
            firstConditionValue: 0,
            firstKind: IrExceptionKind.Explicit,
            secondConditionValue: null,
            secondKind: null);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.Unknown));
            Assert.That(result.UnknownReason, Is.EqualTo(AbstentionReason.UnsupportedEncoding));
        }
    }

    [Test]
    public async Task DeadExplicitThrowWithMatchingSpecificExceptionsIsEquivalent()
    {
        var left = BuildDeadExplicitThrowInput(IrExceptionKind.DivideByZero);
        var right = BuildDeadExplicitThrowInput(IrExceptionKind.DivideByZero);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.Equivalent));
    }

    [Test]
    public async Task GuardedThrowWithBranchMergeMatchesEquivalentReorderedForm()
    {
        var left = BuildGuardedThrowAndMergeInput(swapArms: false, throwKind: IrExceptionKind.DivideByZero, negativeReturnOffset: 1);
        var right = BuildGuardedThrowAndMergeInput(swapArms: true, throwKind: IrExceptionKind.DivideByZero, negativeReturnOffset: 1);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.Equivalent));
    }

    [Test]
    public async Task GuardedThrowWithBranchMergeRefutesWhenExceptionKindDiffers()
    {
        var left = BuildGuardedThrowAndMergeInput(swapArms: false, throwKind: IrExceptionKind.DivideByZero, negativeReturnOffset: 1);
        var right = BuildGuardedThrowAndMergeInput(swapArms: true, throwKind: IrExceptionKind.Overflow, negativeReturnOffset: 1);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.NotEquivalent));
            Assert.That(result.LeftOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Exception));
            Assert.That(result.RightOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Exception));
            Assert.That(result.LeftOutcome?.ExceptionKind, Is.EqualTo(IrExceptionKind.DivideByZero));
            Assert.That(result.RightOutcome?.ExceptionKind, Is.EqualTo(IrExceptionKind.Overflow));
        }
    }

    [Test]
    public async Task GuardedThrowWithBranchMergeRefutesWhenMergedReturnDiffers()
    {
        var left = BuildGuardedThrowAndMergeInput(swapArms: false, throwKind: IrExceptionKind.DivideByZero, negativeReturnOffset: 1);
        var right = BuildGuardedThrowAndMergeInput(swapArms: false, throwKind: IrExceptionKind.DivideByZero, negativeReturnOffset: 2);

        var result = await MethodEquivalenceEngine.VerifyAsync(
            left,
            right,
            Options,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(MethodEquivalenceVerdict.NotEquivalent));
            Assert.That(result.LeftOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Normal));
            Assert.That(result.RightOutcome?.Kind, Is.EqualTo(MethodExecutionOutcomeKind.Normal));
        }
    }

    private static MethodEquivalenceInput BuildGuardedThrowAndMergeInput(
        bool swapArms,
        IrExceptionKind throwKind,
        int negativeReturnOffset)
    {
        var factory = new IrFactory();
        var entry = factory.CreateVariable("x_entry", factory.IntegerType);
        var current = factory.CreateVariable("x", factory.IntegerType);
        var old = factory.CreateVariable("x_old", factory.IntegerType);
        var acc = factory.CreateVariable("acc", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var entryBlock = builder.CreateBlock("entry");
        var throwBlock = builder.CreateBlock("throw");
        var excExit = builder.CreateBlock("exc_exit");
        var branchBlock = builder.CreateBlock("branch");
        var posBlock = builder.CreateBlock("pos");
        var negBlock = builder.CreateBlock("neg");
        var mergeBlock = builder.CreateBlock("merge");

        var xTerm = factory.Variable(current);
        var accTerm = factory.Variable(acc);
        builder.Branch(
            entryBlock,
            factory.CreateOperation(),
            factory.Binary(IrBinaryOperator.Equal, xTerm, factory.Integer(0)),
            throwBlock,
            branchBlock);
        builder.Throw(throwBlock, factory.CreateOperation(), throwKind, excExit);
        builder.ExceptionalExit(excExit, factory.CreateOperation());

        var cond = swapArms
            ? factory.Binary(IrBinaryOperator.LessThan, xTerm, factory.Integer(0))
            : factory.Binary(IrBinaryOperator.GreaterThanOrEqual, xTerm, factory.Integer(0));
        builder.Branch(
            branchBlock,
            factory.CreateOperation(),
            cond,
            swapArms ? negBlock : posBlock,
            swapArms ? posBlock : negBlock);

        builder.Assign(posBlock, factory.CreateOperation(), acc, xTerm);
        builder.Goto(posBlock, factory.CreateOperation(), mergeBlock);

        builder.Assign(
            negBlock,
            factory.CreateOperation(),
            acc,
            factory.Binary(IrBinaryOperator.Add, xTerm, factory.Integer(negativeReturnOffset)));
        builder.Goto(negBlock, factory.CreateOperation(), mergeBlock);

        builder.Return(mergeBlock, factory.CreateOperation(), accTerm);

        return new MethodEquivalenceInput(
            builder.Build(),
            [new MethodEquivalenceParameter(entry, current, old)],
            result,
            ImmutableArray<MethodEquivalenceClause>.Empty,
            HasReceiver: false,
            IsBodyAbstraction: false);
    }

    private static MethodEquivalenceInput BuildBranchThrowInput(
        int firstConditionValue,
        IrExceptionKind firstKind,
        int? secondConditionValue,
        IrExceptionKind? secondKind)
    {
        var factory = new IrFactory();
        var entry = factory.CreateVariable("x_entry", factory.IntegerType);
        var current = factory.CreateVariable("x", factory.IntegerType);
        var old = factory.CreateVariable("x_old", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        var excExit = builder.CreateBlock("exc_exit");
        builder.ExceptionalExit(excExit, factory.CreateOperation());

        var xTerm = factory.Variable(current);
        var throw1 = builder.CreateBlock("throw1");
        var after1 = builder.CreateBlock("after1");
        builder.Branch(
            block,
            factory.CreateOperation(),
            factory.Binary(IrBinaryOperator.Equal, xTerm, factory.Integer(firstConditionValue)),
            throw1,
            after1);
        builder.Throw(throw1, factory.CreateOperation(), firstKind, excExit);

        if (secondConditionValue is { } value && secondKind is { } kind)
        {
            var throw2 = builder.CreateBlock("throw2");
            var ret = builder.CreateBlock("ret");
            builder.Branch(
                after1,
                factory.CreateOperation(),
                factory.Binary(IrBinaryOperator.Equal, xTerm, factory.Integer(value)),
                throw2,
                ret);
            builder.Throw(throw2, factory.CreateOperation(), kind, excExit);
            builder.Return(ret, factory.CreateOperation(), xTerm);
        }
        else
        {
            builder.Return(after1, factory.CreateOperation(), xTerm);
        }

        return new MethodEquivalenceInput(
            builder.Build(),
            [new MethodEquivalenceParameter(entry, current, old)],
            result,
            ImmutableArray<MethodEquivalenceClause>.Empty,
            HasReceiver: false,
            IsBodyAbstraction: false);
    }

    private static MethodEquivalenceInput BuildDeadExplicitThrowInput(IrExceptionKind reachableKind)
    {
        var factory = new IrFactory();
        var entry = factory.CreateVariable("x_entry", factory.IntegerType);
        var current = factory.CreateVariable("x", factory.IntegerType);
        var old = factory.CreateVariable("x_old", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        var deadThrow = builder.CreateBlock("dead_throw");
        var liveThrow = builder.CreateBlock("live_throw");
        var excExit = builder.CreateBlock("exc_exit");
        builder.ExceptionalExit(excExit, factory.CreateOperation());

        var xTerm = factory.Variable(current);
        var impossible = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.GreaterThan, xTerm, factory.Integer(0)),
            factory.Binary(IrBinaryOperator.LessThan, xTerm, factory.Integer(0)));
        builder.Branch(block, factory.CreateOperation(), impossible, deadThrow, liveThrow);
        builder.Throw(deadThrow, factory.CreateOperation(), IrExceptionKind.Explicit, excExit);
        builder.Throw(liveThrow, factory.CreateOperation(), reachableKind, excExit);

        return new MethodEquivalenceInput(
            builder.Build(),
            [new MethodEquivalenceParameter(entry, current, old)],
            result,
            ImmutableArray<MethodEquivalenceClause>.Empty,
            HasReceiver: false,
            IsBodyAbstraction: false);
    }
}
