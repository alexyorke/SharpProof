using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// The opt-in lowering without whole-body retries (docs/design/lowering-core.md).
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
        using var subject = TypedProgramSubject.Create("int Target(int a) { Fill(ref a); return a; } " + Fill,
            perCallFallback: true, admitsUnknownCalls: true);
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
            "int Target(int a) { Spin(a); " + string.Concat(Enumerable.Repeat("a++; ", 300)) + "return a; } " +
            Spin, perCallFallback: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void AnExpandedCalleeStillRunsItsBody()
    {
        using var subject = TypedProgramSubject.Create("int Target(int a) { Twice(ref a); return a; } static void Twice(ref int x) { x = x * 2; }",
            perCallFallback: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var execution = subject.Execute(lowering, [21]);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(42)));
    }
}
