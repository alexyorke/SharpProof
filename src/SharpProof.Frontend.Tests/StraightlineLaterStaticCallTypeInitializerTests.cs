using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StraightlineLaterStaticCallTypeInitializerTests
{
    private const string Declarations = """
        public static class Side
        {
            public static int Hits;
            public static int Touch() { Hits++; return Hits; }
        }
        public class BeforeInitTouch
        {
            public static readonly int Seed = Side.Touch();
            public static int SeedProp { get; } = Side.Touch();
            public static int Read(int x) => Seed + x;
            public static int ReadProp(int x) => SeedProp + x;
            public static int ReadViaHelper(int x) => Helper() + x;
            private static int Helper() => Seed;
            public static int Pure(int x) => x + 1;
        }
        public class BeforeInitOther
        {
            private static readonly int Seed = Side.Touch();
            public static int Read(int x) => Seed + x;
            public static int ReadViaHelper(int x) => Helper() + x;
            private static int Helper() => Seed;
            public static int SometimesRead(int x, bool flag) => flag ? Seed + x : x;
            public static int ReadAfterWrite(int x) { Side.Hits++; return Seed + x; }
            public static int Pure(int x) => x + 2;
        }
        public class BeforeInitThird
        {
            private static readonly int Seed = Side.Touch();
            public static int Read(int x) => Seed + x;
            public static int Pure(int x) => x + 3;
        }
        public sealed class Box { public int Value; }
        public class ExplicitTouch
        {
            public static readonly int Seed;
            static ExplicitTouch() { Seed = Side.Touch(); }
            public static int Read(int x) => Seed + x;
            public static int Pure(int x) => x + 1;
        }
        """;

    // A touching static call on a beforefieldinit type whose first access is
    // not the body's first observation: the initializer may already have run
    // before the earlier observation, so the call keeps the unknown
    // initializer boundary (opaque, effects incomplete) at the call site.
    [TestCase("int Target(int x) => BeforeInitTouch.Read(x) + BeforeInitOther.Read(x);")]
    [TestCase("int Target(int x) { _ = ExplicitTouch.Pure(x); return BeforeInitTouch.Read(x); }")]
    [TestCase("int Target(int x) => BeforeInitTouch.Pure(x) + BeforeInitOther.Read(x);")]
    [TestCase("int Target(int x) { var a = BeforeInitTouch.Pure(x); return a + BeforeInitOther.Read(x); }")]
    [TestCase("int Target(int x) { _ = BeforeInitTouch.Read(x); return BeforeInitOther.Read(x); }")]
    [TestCase("int Target(int x) => BeforeInitTouch.Pure(x) + BeforeInitOther.ReadViaHelper(x);")]
    [TestCase("int Target(int x) => ExplicitTouch.Read(x) + BeforeInitTouch.Read(x);")]
    [TestCase("int Target(int x) => BeforeInitTouch.Pure(x) + BeforeInitTouch.ReadProp(x);")]
    [TestCase("int Target(int x) => BeforeInitTouch.Pure(x) + BeforeInitOther.Read(x) + BeforeInitThird.Read(x);")]
    [TestCase("int Target(int x, int[] a) { int n = a[0]; return BeforeInitTouch.Read(x + n); }")]
    [TestCase("int Target(int x) => BeforeInitTouch.Pure(x) + BeforeInitTouch.Read(x);")]
    [TestCase("int Target(int x) { System.Console.WriteLine(x); return BeforeInitTouch.Read(x); }")]
    [TestCase("int Target(int[] a, bool flag) { int n = a[0]; return n + BeforeInitOther.SometimesRead(1, flag); }")]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + BeforeInitOther.ReadAfterWrite(1); }")]
    [TestCase("int Target(Box b) { int before = b.Value; _ = BeforeInitTouch.Read(1); return before; }")]
    public void LaterStraightlineTouchingStaticCallsKeepTheInitializerBoundary(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True,
            lowered.Classification.Abstention + " | " + string.Join(", ", lowered.Abstentions.Select(static s => s.Reason)));
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("int Target(int x, bool flag) { if (flag) _ = BeforeInitTouch.Pure(x); return BeforeInitOther.Read(x); }")]
    [TestCase("int Target(int x) { try { _ = BeforeInitTouch.Pure(x); } catch { } return BeforeInitOther.Read(x); }")]
    public void TouchingStaticCallsAfterBranchesOrProtectedRegionsStayUnsupported(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
    }
}
