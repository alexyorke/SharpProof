using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TargetTypedInitializerCreationLoweringTests
{
    private const string AutoProperties = "public sealed class P { public int A { get; set; } public int B { get; set; } }";
    private const string Fields = "public sealed class P { public int A; public int B; }";
    private const string Constructed = "public sealed class P { public int A; public int B; public P(int a) { A = a; B = 100; } }";

    [TestCase(AutoProperties, "P q = new() { A = x, B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    [TestCase(Fields, "P q = new() { A = x, B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    [TestCase(Constructed, "P q = new(x) { B = x + 1 }; return q.A * 10 + q.B;", 3, 34)]
    [TestCase(Constructed, "P q = new(x) { }; return q.A * 1000 + q.B;", 3, 3100)]
    [TestCase(Constructed, "P q = new(x) { B = 7 }; return q.B;", 3, 7)]
    [TestCase(Fields, "P q = new() { A = x++, B = x }; return q.A * 100 + q.B * 10 + x;", 3, 344)]
    [TestCase(Fields, "return Make(x).B + Make(x).A;", 3, 4, "static P Make(int x) => new() { B = x + 1 };")]
    [TestCase(Constructed, "return Make(x).B + Make(x).A;", 3, 7, "static P Make(int x) => new(x) { B = x + 1 };")]
    [TestCase(
        "public sealed class P { int a; public int A { get => a; set => a = value + 1; } }",
        "P q = new() { A = x }; return q.A;",
        3,
        4
    )]
    [TestCase(
        "public class Base { public int X; } public sealed class P : Base { public int A; }",
        "P q = new() { X = x, A = 1 }; return q.X * 10 + q.A;",
        3,
        31
    )]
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

    [Test]
    public void TheCreationAllocatesOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { P q = new() { A = x, B = x }; return q.A; }", Fields);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAllocationInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [Test]
    public void ACalleesTargetTypedCreationBinds()
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types =
            "public sealed class P { public int A; } "
            + "public sealed class Box { public int Run(int x) { P q = new() { A = x }; return q.A; } }";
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

    [Test]
    public void ABodyWhoseCalleesCreationsExceedTheWorkStillLowers()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 400));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(x)", 40));
        var member = "int Target(Box box, int x) { return " + calls + "; }";
        var types =
            "public sealed class P { public int A; } "
            + "public sealed class Box { public int Run(int x) { P q = new() { A = x }; "
            + statements
            + "return q.A + x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        using var retried = TypedProgramSubject.Create(member, types);
        var lowering = RoslynProgramLowering.LowerCandidate(
            retried.Graph,
            retried.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
