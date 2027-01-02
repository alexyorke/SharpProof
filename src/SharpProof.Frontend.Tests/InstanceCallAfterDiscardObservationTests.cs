using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Slice D1 of "UnsupportedOperationKind: call source class instance
// [type-initializer]" (baseline 4,302 sole methods): an instance call on a
// type with a type initializer after earlier straight-line observations.
// The observations here are discarded (`_ = data[0];`), which the existing
// leading-initialization planning did not treat as observations, so a later
// establishing read or call could not establish initialization for the
// instance call. Covered shapes that stay rejected are asserted in the
// existing BeforeFieldInitAndExplicitInitializerTests matrix.
[TestFixture]
public sealed class InstanceCallAfterDiscardObservationTests
{
    private const string Declarations = """
        public class Reader
        {
            private static readonly int s_first = System.Console.Read();
            public static readonly int First = s_first;
            public static int ReadStatic() => First;
            public int Read() => First;
            public int ReadMore(int x) => First + x;
            public int Maybe(bool flag) => flag ? First : 0;
        }

        public class Other
        {
            public static readonly int First = System.Console.Read();
            public int Read() => First;
            public int ReadMore(int x) => First + x;
        }

        public sealed class Box { public int Value; public Reader Reader = null!; }
        """;

    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; _ = Reader.First; return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; _ = a.Read(); return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; _ = Reader.ReadStatic(); return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, Reader b, int[] data) { _ = data[0]; _ = b.Read(); return a.ReadMore(1); }")]
    [TestCase("int Target(Other b, int[] data) { _ = data[0]; _ = Other.First; return b.ReadMore(1); }")]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; _ = a.ReadMore(2); return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; _ = data[1]; _ = Reader.First; return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; return a.ReadMore(1); }")]
    [TestCase("int Target(Reader a, Box b) { _ = b.Value; return a.ReadMore(1); }")]
    public void InstanceCallAfterDiscardObservationsRetainsInitializerEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
                .Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All),
            Is.True);
    }

    [TestCase("int Target(Reader a, bool flag, int[] data) { _ = data[0]; return a.Maybe(flag); }")]
    [TestCase("int Target(Box b, int[] data) { _ = data[0]; return b.Reader.ReadMore(1); }")]
    public void InstanceCallWithoutDeferredEstablishingEligibilityRemainsRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }
}
