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
            public static int Sink(int a, int b) => a + b;
        }
        public class BeforeInitTouch
        {
            public static readonly int Seed = Side.Touch();
            public static int SeedProp { get; } = Side.Touch();
            public static int Read(int x) => Seed + x;
            public static int ReadProp(int x) => SeedProp + x;
            public static int Choose(int x) => x > 0 ? Seed : SeedProp;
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
        public class Box
        {
            public int Value;
            public volatile int Volatile;
            public int Auto { get; } = 7;
            public virtual int Virt => Value;
            public void Touch(int x) { Value += x; }
            public int Get() => Value;
        }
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
    [TestCase("int Target(int x) => x > 0 ? BeforeInitTouch.Read(x) : BeforeInitTouch.ReadProp(x);")]
    [TestCase("int Target(int x) => BeforeInitTouch.Choose(x);")]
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

    // Arguments and enclosing receivers/preceding arguments may be plain
    // field reads rooted at entry inputs on other types, and the touching
    // call may be nested in a later invocation or construction argument:
    // the beforefieldinit initializer may run at or sometime before the
    // first access to its type (ECMA-335 II 10.5.3.2), which the entry
    // cover-call already relies on, with its effects unknown thereafter.
    [TestCase("int Target() { var b = new Box(); b.Value = 3; return BeforeInitTouch.Read(b.Value); }")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Auto);")]
    [TestCase("void Target(Box b) { b.Touch(BeforeInitTouch.Read(b.Value)); }")]
    [TestCase("void Target(Box b) { var local = b.Get(); b.Touch(BeforeInitTouch.Read(b.Auto) + local); }")]
    [TestCase("int Target() => Side.Sink(1, BeforeInitTouch.Read(2));")]
    [TestCase("int Target() => Side.Sink(1, BeforeInitTouch.Read(2)) + BeforeInitOther.Read(3);")]
    [TestCase("int Target(int[] a, int x) => System.Math.Max(a[0], BeforeInitTouch.Read(x));")]
    [TestCase("int Target(int[] a, int x) { int n = a[0]; return System.Math.Max(n, BeforeInitTouch.Read(x)); }")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Value + 1);")]
    [TestCase("int Target(Box b, int[] a) => BeforeInitTouch.Read(a[0] + b.Auto);")]
    [TestCase("int Target(Box b) => Side.Sink(b.Value + 1, BeforeInitTouch.Read(b.Auto * 2));")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read((int)(long)b.Auto);")]
    public void LaterStraightlineCallsWithEntryRootedReadArgumentsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True,
            lowered.Classification.Abstention + " | " + string.Join(", ", lowered.Abstentions.Select(static s => s.Reason)));
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);

        // Both timings are covered: the initializer may run at entry, before
        // an argument read (which may itself throw), or at the call after it.
        var unknownEffects = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Count(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All);
        Assert.That(unknownEffects, Is.GreaterThanOrEqualTo(2));
    }

    // Dispatch in an argument, a virtual getter, a read of the callee
    // type's own storage, or any of those in a preceding receiver/argument
    // of an enclosing invocation, breaks the ordering the entry cover-call
    // relied on and stays refused.
    [TestCase("int Target() => BeforeInitTouch.Read(BeforeInitTouch.Seed);")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Get());")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Virt);")]
    [TestCase("int Target(Box b) => Side.Sink(b.Get(), BeforeInitTouch.Read(1));")]
    [TestCase("int Target() => Side.Sink(Side.Touch() + BeforeInitTouch.Seed, BeforeInitTouch.Read(1));")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Value / 2);")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(checked(b.Value + 1));")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Get() + 1);")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Virt + 1);")]
    [TestCase("int Target(Box b) => BeforeInitTouch.Read(b.Volatile + 1);")]
    [TestCase("int Target() => BeforeInitTouch.Read(BeforeInitTouch.Seed + 1);")]
    [TestCase("int Target(Box b) => Side.Sink(b.Value / 2, BeforeInitTouch.Read(1));")]
    public void LaterStraightlineCallsWithDispatchOrOwnStorageArgumentsStayUnsupported(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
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
