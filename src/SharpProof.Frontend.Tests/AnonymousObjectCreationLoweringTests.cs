using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `new { A = a, B = b }` evaluates its values in the order written, then allocates an object of the compiler's anonymous
// class and stores them in it. The model does not know that class, so the storing is an unknown call that may write, and
// the values are its arguments.
[TestFixture]
public sealed class AnonymousObjectCreationLoweringTests
{
    [TestCase("var o = new { A = x, B = x + 1 }; return x * 10;", 3, 30)]
    // An increment in one value reaches the next and the caller.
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

    // A value that faults stops the creation before the object exists, and before the unknown call that stores it.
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

    // One allocation, then one unknown call that may write and nothing else: the constructor only stores its arguments.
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

    // A value that cannot be lowered leaves the creation unlowered, at the value and before any allocation.
    [Test]
    public void AValueTheModelCannotLowerLeavesTheCreationUnlowered()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var o = new { A = x * 2m }; return x; }");
        var approximated = new List<Microsoft.CodeAnalysis.IOperation>();
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { ApproximationObserver = approximated.Add };
        var lowered = RoslynProgramLowering.LowerCandidate(subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.False);
            Assert.That(approximated, Has.Some.InstanceOf<Microsoft.CodeAnalysis.Operations.IBinaryOperation>());
        }
    }

    // A callee's creation binds only as the lowering admits it: a retry that refuses the extension leaves the callee
    // an unknown call.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ACalleesCreationBindsUnlessTheRetryRefusesIt(bool refuse, bool bound)
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types = "public sealed class Box { public int Run(int x) { var o = new { A = x }; return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true,
            refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That((session.BoundExtensions & CalleeExtension.AnonymousObject) != CalleeExtension.None, Is.EqualTo(bound));
    }

    // The body being verified always admits it, whatever the retry refuses.
    [Test]
    public void TheVerifiedBodyAdmitsACreationWhateverTheRetryRefuses()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var o = new { A = x }; return x; }");
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, refuseCalleeExtensions: CalleeExtension.All);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
