using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A read of a field-like event is an unconstrained delegate value, and a subscription is an unknown call to the event's
// accessor. A write to the event, and a source accessor with a body, still abstain.
[TestFixture]
public sealed class EventLoweringTests
{
    [TestCase("void Target() { S?.Invoke(); } public static event System.Action S;")]
    [TestCase("void Target() { S(); } public static event System.Action S;")]
    [TestCase("void Target() { var h = S; if (h != null) h(); } public static event System.Action S;")]
    [TestCase("void Target() { if (S is { } h) h(); } public static event System.Action S;")]
    [TestCase("bool Target() { return S != null; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S += h; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S -= h; } public static event System.Action S;")]
    [TestCase("void Target() { S += () => { }; } public static event System.Action S;")]
    [TestCase("void Target() { S += H; } static void H() { } public static event System.Action S;")]
    [TestCase("void Target(Box b, System.Action h) { b.E += h; } public sealed class Box { public event System.Action E; }")]
    [TestCase("void Target(Box b, System.Action h) { b.E -= h; } public sealed class Box { public event System.Action E; }")]
    [TestCase("void Target(Box b, System.Action h, bool f) { b.E += f ? h : null; } public sealed class Box { public event System.Action E; }")]
    [TestCase("void Target(System.AppDomain d, System.EventHandler h) { d.ProcessExit += h; }")]
    [TestCase("void Target(System.EventHandler h) { System.AppDomain.CurrentDomain.ProcessExit -= h; }")]
    [TestCase("void Target(I i, System.Action h) { i.E += h; } public interface I { event System.Action E; }")]
    [TestCase("void Target(B b, System.Action h) { b.E += h; } public class B { public virtual event System.Action E { add { } remove { } } }")]
    // Every use is in the root body: a callee that does not lower runs as an unknown call, which would hide a refusal.
    public void EventUseLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase("void Target() { S = null; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S = h; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S ??= h; } public static event System.Action S;")]
    [TestCase("void Target() { System.Threading.Interlocked.Exchange(ref S, null); } public static event System.Action S;")]
    [TestCase("void Target() { ref System.Action r = ref S; r = null; } public static event System.Action S;")]
    [TestCase("void Target(Box b, System.Action h) { b.E += h; } public sealed class Box { public event System.Action E { add { } remove { } } }")]
    [TestCase("void Target(System.Action h) { Box.S += h; } public sealed class Box { public static event System.Action S; static Box() { System.Console.WriteLine(); } }")]
    public void EventWriteOrUncheckedAccessorStillAbstains(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
