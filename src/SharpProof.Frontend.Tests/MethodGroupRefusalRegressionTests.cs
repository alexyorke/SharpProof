using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Regression pins for method-group delegates that must stay refused until captured storage is modeled
// (docs/design/captured-storage.md). Each shape captures a static, instance or virtual target, mutates the state
// that target reads through a scalar or reference value, and reads it back through the owner. Lowering must
// abstain rather than prove that the owner's value is unchanged.
[TestFixture]
public sealed class MethodGroupRefusalRegressionTests
{
    [TestCase("int Target(int x) { int before = Holder.Count; System.Action a = Holder.Bump; a(); return Holder.Count == before ? 1 : 0; } sealed class Holder { public static int Count; public static void Bump() { Count++; } }", TestName = "StaticScalarCapture")]
    [TestCase("int Target(int x) { var before = Holder.Current; System.Action a = Holder.Replace; a(); return Holder.Current == before ? 1 : 0; } sealed class Holder { public static Node Current = new Node(); public static void Replace() { Current = new Node(); } } sealed class Node { public int Value; }", TestName = "StaticReferenceCapture")]
    [TestCase("int Target(int x) { var box = new Box(); int before = box.Count; System.Action a = box.Bump; a(); return box.Count == before ? 1 : 0; } sealed class Box { public int Count; public void Bump() { Count++; } }", TestName = "InstanceScalarCapture")]
    [TestCase("int Target(int x) { var box = new Box(); var before = box.Current; System.Action a = box.Replace; a(); return box.Current == before ? 1 : 0; } sealed class Box { public Node Current = new Node(); public void Replace() { Current = new Node(); } } sealed class Node { public int Value; }", TestName = "InstanceReferenceCapture")]
    [TestCase("int Target(int x) { Base b = new Derived(); int before = b.Count; System.Action a = b.Bump; a(); return b.Count == before ? 1 : 0; } class Base { public int Count; public virtual void Bump() { } } sealed class Derived : Base { public override void Bump() { Count++; } }", TestName = "VirtualScalarCapture")]
    [TestCase("int Target(int x) { Base b = new Derived(); var before = b.Current; System.Action a = b.Replace; a(); return b.Current == before ? 1 : 0; } class Base { public Node Current = new Node(); public virtual void Replace() { } } sealed class Derived : Base { public override void Replace() { Current = new Node(); } } sealed class Node { public int Value; }", TestName = "VirtualReferenceCapture")]
    public void MethodGroupDelegateStaysRefused(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.False,
            "A method-group delegate that mutates its captured state must stay refused until captured storage is modeled. " + members);
    }

    // Controls: the same mutation through a direct call lowers exactly, so the refusals above come from the
    // method-group conversion and not from the mutated state itself.
    [TestCase("int Target(int x) { int before = Holder.Count; Holder.Bump(); return Holder.Count == before ? 1 : 0; } sealed class Holder { public static int Count; public static void Bump() { Count++; } }", TestName = "StaticDirectCallControl")]
    [TestCase("int Target(int x) { var box = new Box(); int before = box.Count; box.Bump(); return box.Count == before ? 1 : 0; } sealed class Box { public int Count; public void Bump() { Count++; } }", TestName = "InstanceDirectCallControl")]
    public void DirectCallControlLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }
}
