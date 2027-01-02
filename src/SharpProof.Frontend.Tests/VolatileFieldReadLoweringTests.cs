using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class VolatileFieldReadLoweringTests
{
    private const string Types =
        "public sealed class Cell { public volatile int V; public static volatile int S; public volatile string Name; } "
        + "public struct Pair { public volatile int V; } "
        + "public sealed class PairBox { public Pair P; } "
        + "public static class Started { public static volatile int S; [System.ThreadStatic] public static volatile int Local; "
        + "public static Cell Instance; static Started() { System.Console.WriteLine(); } }";

    [TestCase("int Target(Cell c) { return c.V; }", 1)]
    [TestCase("(int, int) Target(Cell c, int n) => (c.V, n);", 1)]
    [TestCase("int Target() { return Cell.S; }", 1)]
    [TestCase("int Target(Cell c) { return c.V + c.V; }", 2)]
    [TestCase("string Target(Cell c) { return c.Name; }", 1)]
    [TestCase("int? Target(Cell c) { return c?.V; }", 1)]
    [TestCase("int Target(Cell c) { int F() => c.V; return F(); }", 1)]
    [TestCase("int Target(Pair p) { return p.V; }", 1)]
    [TestCase("int Target() { Pair p = default; return p.V; }", 1)]
    [TestCase("int Target(PairBox b) { return b.P.V; }", 1)]
    [TestCase("int Target(Pair? p) { return p?.V ?? 0; }", 1)]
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

    [TestCase("void Target(Pair p) { p.V = 1; }")]
    [TestCase("void Target() { Pair p = default; p.V = 1; }")]
    [TestCase("void Target(PairBox b) { b.P.V = 1; }")]
    [TestCase("void Target(Cell c) { c.V = 1; }")]
    public void EachWriteSynchronizes(string members)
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
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(havocs, Has.Length.EqualTo(1));
            Assert.That(
                calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Synchronizes)
            );
        }
    }

    // A lambda body is not lowered into the outer program: returned delegates
    // allocate opaquely and invocations are opaque All-effects calls, which
    // subsume the volatile read's effects. No synchronization snapshot is
    // emitted (or needed) at this level.
    [Test]
    public void InvokedLambdaVolatileReadIsAnOpaqueAllEffectsCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Cell c) { var f = (System.Func<int>)(() => c.V); return f(); }", Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        Assert.That(
            calls.Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All).ToImmutableArray(),
            Has.Length.EqualTo(1));
        Assert.That(
            calls.Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.Synchronizes).ToImmutableArray(),
            Is.Empty);
    }

    [Test]
    public void WithoutOpaqueCallsTheReadIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("int Target(Cell c) { return c.V; }", Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("void Target(Cell c) { c.V++; }")]
    [TestCase("int Target(Cell c) { ref int r = ref c.V; return r; }")]
    [TestCase("int Target(Pair p) { ref int r = ref p.V; return r; }")]
    [TestCase("int Target() { return Started.S; }")]
    [TestCase("void Target() { Started.S = 1; }")]
    [TestCase("void Target() { Started.Local = 1; }")]
    [TestCase("int Target() { return Started.Instance.V; }")]
    public void OtherVolatileAccessesStayRefused(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
