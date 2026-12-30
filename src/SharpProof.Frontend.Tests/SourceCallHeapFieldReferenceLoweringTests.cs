using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceCallHeapFieldReferenceLoweringTests
{
    private const string Supporting = """
        public class Sink
        {
            public int Take(ref int value) { value += 1; return value; }
            public int TakeOut(out int value) { value = 9; return value; }
            public int TakePlus(ref int value, int extra) { value += extra; return value; }
            public T TakeGeneric<T>(ref T value) { return value; }
            public static int TakeStatic(ref int value) { value += 2; return value; }
            public virtual int TakeVirtual(ref int value) { value += 3; return value; }
        }
        public sealed class DerivedSink : Sink { public override int TakeVirtual(ref int value) { value += 4; return value; } }
        public class RefBox { public int Value; public RefBox(ref int value) { Value = value; } }
        public class Holder { public int Value; public Holder Inner = new Holder(); }
        """;

    [TestCase("int Target(Sink s, Holder h) => s.Take(ref h.Value);")]
    [TestCase("int Target(Sink s, Holder h) => s.TakeOut(out h.Value);")]
    [TestCase("int Target(Sink s, Holder h) => s.Take(ref h.Inner.Value);")]
    [TestCase("int Target(Sink s, Holder h, int x) => s.TakePlus(ref h.Value, x);")]
    [TestCase("int Target(Sink s, Holder h) => s.TakeGeneric(ref h.Value);")]
    [TestCase("int Target(Holder h) => Sink.TakeStatic(ref h.Value);")]
    [TestCase("int Target(DerivedSink s, Holder h) => s.TakeVirtual(ref h.Value);")]
    [TestCase("int Target(Sink s, Holder h) { var local = h; return s.Take(ref local.Value); }")]
    public void HeapClassFieldReferenceSourceCallsLowerAsOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
            Does.Contain(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(Holder h) { var b = new RefBox(ref h.Value); return b.Value; }")]
    public void ConstructorHeapClassFieldReferenceStillLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
    }

    [TestCase("int Target(Sink s, int[] a) => s.Take(ref a[0]);")]
    [TestCase("int Target(Sink s, int[] a) => s.TakeOut(out a[0]);")]
    public void ArrayElementReferenceSourceCallsRemainRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }
}
