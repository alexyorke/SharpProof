using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NewSourceClassHeapReferenceArgumentLoweringTests
{
    private const string Supporting = """
        public class Plain { public int Value; public Plain(int value) { Value = value; } }
        public class Box<T> { public T Value; public Box(T value) { Value = value; } }
        public class RefBox { public int Value; public RefBox(ref int value) { Value = value; } }
        public class OutBox { public int Value; public OutBox(out int value) { value = 7; Value = value; } }
        public class RefOutBox { public int Value; public RefOutBox(ref int a, out int b) { b = a + 1; Value = b; } }
        public class RefPlusBox { public int Value; public RefPlusBox(ref int a, int b) { Value = a + b; } }
        public record RefRec { public int X; public RefRec(ref int x) { X = x; } }
        public class BoxRef<T> { public T Value; public BoxRef(ref T value) { Value = value; } }
        public record GenericRefRec<T> { public T X; public GenericRefRec(ref T x) { X = x; } }
        public class Holder
        {
            public int Value;
            public Holder Inner = new Holder();
            private int _slot;
            public ref int RefProp => ref _slot;
        }
        """;

    [TestCase("int Target(Holder h) { var b = new RefBox(ref h.Value); return b.Value; }")]
    [TestCase("int Target(Holder h) { var b = new OutBox(out h.Value); return h.Value; }")]
    [TestCase("int Target(Holder h) { var b = new RefBox(ref h.Inner.Value); return b.Value; }")]
    [TestCase("int Target(Holder h, int x) { var local = h; local.Value = x; var b = new RefBox(ref local.Value); return b.Value; }")]
    [TestCase("int Target(Holder h) { var r = new RefRec(ref h.Value); return r.X; }")]
    [TestCase("int Target(Holder h) { var b = new BoxRef<int>(ref h.Value); return b.Value; }")]
    [TestCase("int Target(Holder h) { var r = new GenericRefRec<int>(ref h.Value); return r.X; }")]
    [TestCase("int Target(Holder h, Holder other) { var b = new RefOutBox(ref h.Value, out other.Value); return b.Value; }")]
    [TestCase("int Target(Holder h, int x) { var b = new RefPlusBox(ref h.Value, x); return b.Value; }")]
    public void ClassFieldByReferenceConstructorArgumentsLowerAsOpaqueConstruction(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
            Does.Contain(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind),
            Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("int Target(int x) { int y = x; var b = new Plain(y); return b.Value; }")]
    [TestCase("int Target(int x) { int y = x; var b = new RefBox(ref y); return b.Value; }")]
    [TestCase("int Target(int x) { int y = x; var b = new Box<int>(y); return b.Value; }")]
    public void LocalByReferenceAndPlainAllocationsStillLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
    }

    [TestCase("int Target(Holder h) { var b = new RefBox(ref h.Value); return b.Value; }")]
    [TestCase("int Target(int[] a) { var b = new OutBox(out a[0]); return a[0]; }")]
    public void ClassFieldByReferenceConstructorArgumentsRequireOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("int Target(int[] a) { var b = new RefBox(ref a[0]); return b.Value; }")]
    [TestCase("int Target(Holder h) { var b = new RefBox(ref h.RefProp); return b.Value; }")]
    public void MutableArrayAndRefPropertyPlacesRemainRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }
}
