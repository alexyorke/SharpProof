using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A target-typed `new(arguments) { Member = value }` of a class. The control-flow graph captures the created object,
// runs the initializer's assignments on the capture, and converts the captured reference to the type it creates. The
// conversion keeps the reference, as it does for `new(arguments)` without an initializer and for `new T(arguments) { ... }`.
[TestFixture]
public sealed class TargetTypedInitializerCreationLoweringTests
{
    private const string AutoProperties = "public sealed class P { public int A { get; set; } public int B { get; set; } }";
    private const string Fields = "public sealed class P { public int A; public int B; }";
    private const string Constructed = "public sealed class P { public int A; public int B; public P(int a) { A = a; B = 100; } }";

    [TestCase(AutoProperties, "P q = new() { A = x, B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    [TestCase(Fields, "P q = new() { A = x, B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    [TestCase(Constructed, "P q = new(x) { B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    // The constructor's stores stay when the initializer does not name them.
    [TestCase(Constructed, "P q = new(x) { }; return q.A * 1000 + q.B;", 3, 3100)]
    // The initializer runs after the constructor, so it replaces what the constructor stored.
    [TestCase(Constructed, "P q = new(x) { B = 7 }; return q.B;", 3, 7)]
    // Values evaluate in order, and an increment in one of them reaches the next and the caller.
    [TestCase(Fields, "P q = new() { A = x++, B = x }; return q.A * 100 + q.B * 10 + x;", 3, 344)]
    // The object is built in a callee and returned as a target-typed creation.
    [TestCase(Fields, "return Make(x).B + Make(x).A;", 3, 4, "static P Make(int x) => new() { B = x + 1 };")]
    [TestCase(Constructed, "return Make(x).B + Make(x).A;", 3, 7, "static P Make(int x) => new(x) { B = x + 1 };")]
    // A setter that runs code runs it on the captured object.
    [TestCase("public sealed class P { int a; public int A { get => a; set => a = value + 1; } }", "P q = new() { A = x }; return q.A;", 3, 4)]
    // A field of a source base class.
    [TestCase("public class Base { public int X; } public sealed class P : Base { public int A; }", "P q = new() { X = x, A = 1 }; return q.X * 10 + q.A;", 3, 31)]
    // Two objects stay apart.
    [TestCase(Fields, "P q = new() { A = x }; P r = new() { A = x + 1 }; q.B = 5; return q.A * 100 + r.A * 10 + r.B;", 3, 340)]
    public void TheCapturedObjectKeepsTheCompiledFieldValues(string declaration, string body, int input, int expected, string members = "")
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + members, declaration);
        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var execution = subject.Execute(lowering, [input]);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    // A value that faults stops the creation before the object is used.
    [TestCase(AutoProperties, "P q = new() { A = 10 / x }; return q.A;")]
    [TestCase(Fields, "P q = new() { A = 1, B = 10 / x }; return q.A;")]
    [TestCase(Constructed, "P q = new(x) { B = 10 / x }; return q.A;")]
    public void AFaultInTheInitializerFaults(string declaration, string body)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }", declaration);
        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    // The creation is one allocation, whatever the initializer stores.
    [Test]
    public void TheCreationAllocatesOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { P q = new() { A = x, B = x }; return q.A; }", Fields);
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
    }

    // A callee's target-typed creation binds only as the lowering admits it: a retry that refuses the extensions
    // leaves the callee an unknown call.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ACalleesTargetTypedCreationBindsUnlessTheRetryRefusesIt(bool refuse, bool bound)
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types = "public sealed class P { public int A; } " +
            "public sealed class Box { public int Run(int x) { P q = new() { A = x }; return q.A; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true,
            refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That((session.BoundExtensions & CalleeExtension.TargetTypedInitializer) != CalleeExtension.None, Is.EqualTo(bound));
    }

    // The body being verified always admits it, whatever the retry refuses.
    [Test]
    public void TheVerifiedBodyAdmitsATargetTypedCreationWhateverTheRetryRefuses()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { P q = new() { A = x }; return q.A; }",
            "public sealed class P { public int A; }");
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, refuseCalleeExtensions: CalleeExtension.All);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Callees whose creations bind can together need more work than the body has, which they did not when each
    // was an unknown call. Lowering again without them gives back the exact lowering.
    [Test]
    public void ARetryRecoversABodyWhoseCalleesCreationsExhaustedTheWork()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 400));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(x)", 40));
        var member = "int Target(Box box, int x) { return " + calls + "; }";
        var types = "public sealed class P { public int A; } " +
            "public sealed class Box { public int Run(int x) { P q = new() { A = x }; " + statements + "return q.A + x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        var first = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(first.IsExact, Is.False, "the callees' expansions exceed the work");
        Assert.That(first.ConstructionLimitExceeded, Is.True);
        Assert.That(session.BoundExtensions & CalleeExtension.TargetTypedInitializer, Is.EqualTo(CalleeExtension.TargetTypedInitializer));

        using var retried = TypedProgramSubject.Create(member, types);
        var lowering = RoslynProgramLowering.LowerCandidate(retried.Graph, retried.Context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
