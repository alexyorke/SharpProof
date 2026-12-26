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
    [TestCase("int Target<T>(T x) { System.Func<T, T> f = Twice<T>; return 1; } static T Twice<T>(T y) { return y; }")]
    [TestCase("int Target(int x) { static int Local(int y) { return y + y; } System.Func<int, int> f = Local; return f(x); }")]
    [TestCase("int Target<T>(T x) { static T Local(T y) { return y; } System.Func<T, T> f = Local; return 1; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = GenericStatic<int>.Twice; return f(x); }")]
    [TestCase("int Target<T>(T x) { System.Func<T, T> f = GenericStatic<T>.Twice; return 1; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = EffectfulInit.Twice; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = T.Apply; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = T.Default; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = new System.Func<int, int>(T.Apply); return f(x); }")]
    public void StaticMethodGroupConversionLowersAsAnUnknownReference(string members)
    {
        using var subject = TypedProgramSubject.Create(members,
            " public static class Other { public static int Twice(int y) { return y; } }" +
            " public static class Outer { public static int Ext(this string s) { return 1; } }" +
            " public static class GenericStatic<T> { public static T Twice(T y) { return y; } }" +
            " public static class EffectfulInit { static readonly int Seed = System.Environment.ProcessorCount; public static int Twice(int y) { return y + Seed; } }" +
            " public interface IStaticOp<T> { static abstract int Apply(int y); static virtual int Default(int y) { return y; } }");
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
    [TestCase("int Target(Generic<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target<T>(Generic<T> g) { System.Func<T, T> f = g.Echo; return 1; }")]
    [TestCase("int Target(GenericDerived<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Identity<int>; return 1; }")]
    [TestCase("int Target<T>(Box box) { System.Func<T, T> f = box.Identity<T>; return 1; }")]
    [TestCase("int Target(string s) { System.Func<string, bool> f = s.Contains; return 1; }")]
    [TestCase("int Target(GenericBase<int> g) { System.Func<int, int> f = g.Virtual; return 1; }")]
    [TestCase("int Target(IGeneric<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target<T>(IGeneric<T> g) { System.Func<T, T> f = g.Echo; return 1; }")]
    [TestCase("System.Func<string> Target(int[] a) { return a.ToString; }")]
    [TestCase("System.Func<object> Target(int[] a) { return a.Clone; }")]
    [TestCase("System.Func<string> Target<T>(T x) where T : class { return x.ToString; }")]
    [TestCase("System.Func<int, int> Target<T>(T x) where T : Base { return x.Twice; }")]
    [TestCase("System.Func<int, int> Target<T>(T x) where T : class, IShape { return x.Area; }")]
    public void InstanceMethodGroupConversionLowers(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }

    [TestCase("int Target(string s) { return Apply(s.Ext); } static int Apply(System.Func<int> f) { return 1; } static int Ext(this string s) { return 1; }")]
    [TestCase("int Target(Shape s) { System.Func<int, int> f = s.Twice; return 1; }")]
    [TestCase("int Target<T>(T s) where T : IShape { System.Func<int, int> f = s.Area; return 1; }")]
    [TestCase("int Target(int x) { int Local(int y) { return x + y; } System.Func<int, int> f = Local; return 1; }")]
    public void OtherMethodGroupsStillStop(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False, members);
    }

    // Without unknown calls, an interface method cannot be read from an object that may answer at run time,
    // and an unmodeled static initializer or static abstract interface target stays refused.
    [TestCase("System.Func<int, int> Target(IShape s) { return s.Area; }")]
    [TestCase("System.Func<int, int> Target() { return EffectfulInit.Twice; }")]
    [TestCase("System.Func<int, int> Target<T>() where T : IStaticOp<T> { return T.Apply; }")]
    public void AnUnknownMethodGroupNeedsUnknownCalls(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets +
            " public static class EffectfulInit { static readonly int Seed = System.Environment.ProcessorCount; public static int Twice(int y) { return y + Seed; } }" +
            " public interface IStaticOp<T> { static abstract int Apply(int y); }");
        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
    }

    private const string InstanceTargets =
        " public class Base { public int Twice(int y) { return y; } public virtual int Virtual(int y) { return y; } }" +
        " public sealed class Box { public Box Self = null; public int Twice(int y) { return y; } public T Identity<T>(T y) { return y; } }" +
        " public interface IShape { int Area(int y); } public struct Shape { public int Twice(int y) { return y; } }" +
        " public sealed class Generic<T> { public int Twice(int y) { return y; } public T Echo(T y) { return y; } } public sealed class GenericDerived<T> : Base { }" +
        " public class GenericBase<T> { public virtual int Virtual(int y) { return y; } } public interface IGeneric<T> { int Twice(int y); T Echo(T y); }";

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
