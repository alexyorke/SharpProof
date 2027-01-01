using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ExactVirtualDispatchLoweringTests
{
    private const string Types =
        "public interface I { int Compute(int x); int Value { get; set; } } "
        + "public class A : I { public virtual int Compute(int x) => x + 1; public virtual int Value { get => 1; set { } } } "
        + "public class B : A { public override int Compute(int n) => n + 2; public override int Value { get => 2; set { } } } "
        + "public sealed class C : B { public new int Compute(int n) => n + 3; } ";

    [TestCase("int Target(C c, int x) => ((A)c).Compute(x: x);")]
    [TestCase("int Target(C c, int x) => ((I)(A)c).Compute(x);")]
    [TestCase("int Target(C c) => ((A)c).Value;")]
    [TestCase("int Target(C c) => ((I)c).Value;")]
    [TestCase("void Target(C c, int x) { ((I)c).Value = x; }")]
    public void AnUpcastPreservesTheSealedReceiverSlot(string members)
    {
        using var subject = TypedProgramSubject.Create(members, Types);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("int Target(A a, int x) => a.Compute(x);")]
    [TestCase("int Target(I i, int x) => i.Compute(x);")]
    [TestCase("int Target(B b, int x) => ((I)b).Compute(x);")]
    public void AnOpenReceiverCannotSelectAnImplementation(string members)
    {
        using var subject = TypedProgramSubject.Create(members, Types);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
