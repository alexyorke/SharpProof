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

    // A static method group of the compilation converts to an unknown delegate reference that may have been allocated.
    // Invoking it is an unknown call; an instance or extension method group over a value keeps its label.
    [TestCase("int Target(int x) { System.Func<int, int> f = Twice; return x; } static int Twice(int y) { return y + y; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = Twice; return f(x); } static int Twice(int y) { return y + y; }")]
    [TestCase("int Target(int x) { return Apply(Twice, x); } static int Apply(System.Func<int, int> f, int v) { return f(v); } static int Twice(int y) { return y + y; }")]
    [TestCase("int Target(int x) { return Apply(Other.Twice, x); } static int Apply(System.Func<int, int> f, int v) { return f(v); }")]
    [TestCase("int Target(int x) { return Apply(Twice<int>, x); } static int Apply(System.Func<int, int> f, int v) { return 1; } static T Twice<T>(T y) { return y; }")]
    [TestCase("int Target(int x) { return Apply(Outer.Ext); } static int Apply(System.Func<string, int> f) { return 1; }")]
    [TestCase("int Target(int x) { return Apply(Outer.Ext); } static int Apply(System.Func<string, int> f) { return f(null); }")]
    public void StaticMethodGroupConversionLowersAsAnUnknownReference(string members)
    {
        using var subject = TypedProgramSubject.Create(members, " public static class Other { public static int Twice(int y) { return y; } } public static class Outer { public static int Ext(this string s) { return 1; } }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<SharpProof.Ir.IrHavocInstruction>().Any(havoc => havoc.Origin == SharpProof.Ir.IrHavocOrigin.Approximation), Is.True);
    }

    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Twice; return x(f); } static int x(System.Func<int, int> f) { return 1; }")]
    [TestCase("int Target(string s) { return Apply(s.Ext); } static int Apply(System.Func<int> f) { return 1; } static int Ext(this string s) { return 1; }")]
    public void OtherMethodGroupsStillStop(string members)
    {
        using var subject = TypedProgramSubject.Create(members, " public sealed class Box { public int Twice(int y) { return y; } }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False, members);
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
