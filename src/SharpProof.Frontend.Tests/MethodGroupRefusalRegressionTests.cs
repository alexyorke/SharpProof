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
    // Invoking it is an unknown call.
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
    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Self.Self.Twice; return 1; }")]
    [TestCase("int Target(int x) { return Apply(new Box().Twice); } static int Apply(System.Func<int, int> f) { return 1; }")]
    [TestCase("int Target(Box box) { System.Func<int, int> f; f = box.Self.Twice; return 1; }")]
    [TestCase("int Target(Derived d) { System.Func<int, int> f = d.Twice; return 1; } public sealed class Derived : Base { }")]
    [TestCase("int Target(Base b) { System.Func<int, int> f = b.Virtual; return 1; }")]
    [TestCase("int Target(IShape s) { System.Func<int, int> f = s.Area; return 1; }")]
    [TestCase("int Target(IShape s) { System.Func<int, int> f = new System.Func<int, int>(s.Area); return 1; }")]
    [TestCase("System.Func<string> Target(object o) { return o.ToString; }")]
    [TestCase("System.Func<int, int> Target(IShape s) { return s.Area; }")]
    public void InstanceMethodGroupConversionLowers(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }

    [TestCase("int Target(string s) { return Apply(s.Ext); } static int Apply(System.Func<int> f) { return 1; } static int Ext(this string s) { return 1; }")]
    [TestCase("int Target(Shape s) { System.Func<int, int> f = s.Twice; return 1; }")]
    [TestCase("int Target(Generic<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target(GenericDerived<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Identity<int>; return 1; }")]
    [TestCase("int Target(string s) { System.Func<string, bool> f = s.Contains; return 1; }")]
    [TestCase("int Target(GenericBase<int> g) { System.Func<int, int> f = g.Virtual; return 1; }")]
    [TestCase("int Target(IGeneric<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    public void OtherMethodGroupsStillStop(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False, members);
    }

    // Without unknown calls, an interface method cannot be read from an object that may answer at run time.
    [Test]
    public void AnInterfaceTargetNeedsUnknownCalls()
    {
        using var subject = TypedProgramSubject.Create("System.Func<int, int> Target(IShape s) { return s.Area; }", InstanceTargets);
        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
    }

    private const string InstanceTargets =
        " public class Base { public int Twice(int y) { return y; } public virtual int Virtual(int y) { return y; } }" +
        " public sealed class Box { public Box Self = null; public int Twice(int y) { return y; } public T Identity<T>(T y) { return y; } }" +
        " public interface IShape { int Area(int y); } public struct Shape { public int Twice(int y) { return y; } }" +
        " public sealed class Generic<T> { public int Twice(int y) { return y; } } public sealed class GenericDerived<T> : Base { }" +
        " public class GenericBase<T> { public virtual int Virtual(int y) { return y; } } public interface IGeneric<T> { int Twice(int y); }";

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
