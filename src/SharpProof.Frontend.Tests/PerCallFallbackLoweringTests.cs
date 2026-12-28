using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// One lowering with a per-call fallback.
[TestFixture]
public sealed class PerCallFallbackLoweringTests
{
    // A callee that cannot be expanded: the IR has no dynamic operations.
    private const string Fill = "static void Fill(ref int x) { dynamic d = x; x = (int)d; }";

    // A callee that needs more work than the callees have.
    private static readonly string Spin = "static void Spin(int x) { " + string.Concat(Enumerable.Repeat("x++; ", 6000)) + "}";

    [Test]
    public void AFailedReferenceCalleeBecomesAnUnknownCall()
    {
        using var subject = TypedProgramSubject.Create("int Target(int a) { Fill(ref a); return a; } " + Fill, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrHavocInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void ACalleeThatExhaustsItsPoolDoesNotStarveTheBody()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { Spin(a); " + string.Concat(Enumerable.Repeat("a++; ", 300)) + "return a; } " + Spin,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void AnExpandedCalleeStillRunsItsBody()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { Twice(ref a); return a; } static void Twice(ref int x) { x = x * 2; }",
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [21]);

        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(42)));
    }

    // Callees lower and are copied from one pool, which runs out at either step.
    // A call that cannot be copied runs unexpanded; one that cannot even be prepared ends the
    // lowering out of work.
    [Test]
    public void CalleesThatExhaustTheirPoolNeverLeaveAnotherKindOfFailure()
    {
        for (var statements = 20; statements <= 200; statements += 3)
        {
            using var subject = TypedProgramSubject.Create(
                "int Target(int a) { "
                    + string.Concat(Enumerable.Repeat("a = Step(a); ", 8))
                    + "return a; } static int Step(int x) { "
                    + string.Concat(Enumerable.Repeat("x++; ", statements))
                    + "return x; }",
                admitsUnknownCalls: true
            );
            var session = TotalSourceCallSession.CreatePrepared(
                subject.Compilation,
                static _ => true,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );
            var lowering = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
                subject.Graph
            );
            Assert.That(
                lowering.IsExact || lowering.ConstructionLimitExceeded,
                Is.True,
                statements + ": " + lowering.Classification.Abstention
            );
        }
    }

    [Test]
    public void AnExpandedReferenceCalleeKeepsItsCallSite()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { Twice(ref a); return a; } static void Twice(ref int x) { x = x * 2; }"
        );
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var lowering = new RoslynTotalProgramLowerer(
            subject.Context,
            TestContext.CurrentContext.CancellationToken,
            session,
            captureShadowCallAncestry: true
        ).Lower(subject.Graph);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // The body's own instructions can leave less room than the estimate keeps
    // for them. The call whose copy would then overflow runs unexpanded.
    [Test]
    public void ABodyNearTheInstructionLimitCopiesNoCallee()
    {
        var callee = "static int Step(int x) { " + string.Concat(Enumerable.Repeat("x++; ", 600)) + "return x; }";
        bool Exact(int own, string call)
        {
            using var subject = TypedProgramSubject.Create(
                "int Target(int a) { " + call + string.Concat(Enumerable.Repeat("a++; ", own)) + "return a; } " + callee,
                admitsUnknownCalls: true
            );
            return subject.LowerSourceCalls(false, opaqueCalls: true).IsExact;
        }
        var most = 4000;
        while (!Exact(most, string.Empty))
        {
            most -= 100;
        }

        Assert.That(Exact(most - 100, "a = Step(a); "), Is.True, most.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // A refusing session runs an eligible callee as an unknown call. One that
    // spares the other kinds still refuses a by-value call.
    [TestCase(false)]
    [TestCase(true)]
    public void ARefusingSessionDoesNotExpandAByValueCallee(bool onlyPlainCalls)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { return Twice(a); } static int Twice(int x) => x * 2;",
            admitsUnknownCalls: true
        );
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            refusesExpansion: true,
            unknownInitializerCalls: true,
            refusesOnlyPlainCalls: onlyPlainCalls
        );
        var lowering = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }
}
