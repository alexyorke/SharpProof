using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousObjectCreationLoweringTests
{
    [TestCase("var o = new { A = x, B = x + 1 }; return x * 10;", 3, 30)]
    [TestCase("var o = new { A = (nint)x + 1 }; return x;", 3, 3)]
    [TestCase("var o = new { A = x++, B = x }; return x * 10;", 3, 40)]
    [TestCase("var o = new { A = new { B = x }, C = x }; return x;", 3, 3)]
    [TestCase("var o = new { x, Name = \"a\" }; return x + 1;", 3, 4)]
    [TestCase("return Make(x) + Make(x + 1);", 3, 7, "static int Make(int x) { var o = new { A = x }; return x; }")]
    public void TheCreationLowersExactly(string body, int input, int expected, string members = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("var o = new { A = 10 / x }; return 1;")]
    [TestCase("var o = new { A = 1, B = 10 / x }; return 1;")]
    public void AFaultInAValueFaults(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");

        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void TheCreationAllocatesOnceAndStoresThroughAnUnknownCallThatMayWrite()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var o = new { A = x, B = x }; return x; }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToList();
        var calls = instructions.OfType<IrCallInstruction>().ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
            Assert.That(calls, Has.Count.EqualTo(1));
            Assert.That(calls[0].Arguments, Has.Length.EqualTo(2));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.Writes));
        }
    }

    [Test]
    public void AValueTheModelCannotLowerLeavesTheCreationUnlowered()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var o = new { A = (nint?)x + 1 }; return x; }");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [Test]
    public void ACalleesCreationBinds()
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types = "public sealed class Box { public int Run(int x) { var o = new { A = x }; return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
