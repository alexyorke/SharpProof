using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A read of a volatile field is one synchronization site, a heap havoc and a fresh value. It is admitted only in a claim body
// and only as a value.
[TestFixture]
public sealed class VolatileFieldReadLoweringTests
{
    private const string Types =
        "public sealed class Cell { public volatile int V; public static volatile int S; public volatile string Name; } "
        + "public struct Pair { public volatile int V; } "
        + "public static class Started { public static volatile int S; public static Cell Instance; static Started() { System.Console.WriteLine(); } }";

    [TestCase("int Target(Cell c) { return c.V; }", 1)]
    [TestCase("int Target() { return Cell.S; }", 1)]
    [TestCase("int Target(Cell c) { return c.V + c.V; }", 2)]
    [TestCase("string Target(Cell c) { return c.Name; }", 1)]
    [TestCase("int? Target(Cell c) { return c?.V; }", 1)]
    public void EachReadSynchronizes(string members, int reads)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        var havocs = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(static havoc => havoc.HavocKind == IrHavocKind.Memory)
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Has.Length.EqualTo(reads));
            Assert.That(havocs, Has.Length.EqualTo(reads));
            Assert.That(
                calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Synchronizes)
            );
        }
    }

    [Test]
    public void WithoutOpaqueCallsTheReadIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("int Target(Cell c) { return c.V; }", Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    // A store, an increment, a reference, a field of a struct, a static whose type initialization is not admitted and a
    // receiver the model cannot lower stay refused.
    [TestCase("void Target(Cell c) { c.V = 1; }")]
    [TestCase("void Target(Cell c) { c.V++; }")]
    [TestCase("int Target(Cell c) { ref int r = ref c.V; return r; }")]
    [TestCase("int Target(Pair p) { return p.V; }")]
    [TestCase("int Target() { return Started.S; }")]
    [TestCase("int Target() { return Started.Instance.V; }")]
    public void OtherVolatileAccessesStayRefused(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
