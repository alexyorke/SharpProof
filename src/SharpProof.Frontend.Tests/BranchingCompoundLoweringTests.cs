using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class BranchingCompoundLoweringTests
{
    [TestCase("System.Action Target(System.Action left, System.Action right) { var local = left; return local += right; }")]
    [TestCase("System.Action Target(System.Action left, System.Action right) { var local = left; return local -= right; }")]
    [TestCase(
        "System.Action Target(System.Action left, System.Action right, bool h) { var local = left; return local += h ? (local = null) : right; }"
    )]
    public void LocalDelegateUpdatesRetainBothOperandsAndRuntimeEffects(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(call.Arguments.Length, Is.EqualTo(2));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            lowered
                .Program.Blocks.Select(block => block.Terminator)
                .OfType<IrThrowInstruction>()
                .Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown),
            Is.True
        );
    }

    [TestCase("System.Action Target(System.Action left) { var local = left; return local += (local = null); }")]
    [TestCase("System.Action Target(System.Action left) { var local = left; return local -= (local = null); }")]
    public void LocalDelegateUpdatesWithNullKeepTheOldReference(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        System.Action left = () => { };

        Assert.That(subject.Invoke([left]), Is.SameAs(left));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase(
        "System.Action<string> Target(System.Action<string> left, System.Action<string> right) { var local = left; return local += right; }"
    )]
    [TestCase(
        "System.Action<string> Target(System.Action<string> left, System.Action<string> right) { var local = left; return local -= right; }"
    )]
    public void LocalDelegateUpdatesCanRejectDifferentRuntimeTypes(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        System.Action<object> left = _ => { };
        System.Action<string> right = _ => { };

        Assert.That(subject.Invoke([left, right]), Is.InstanceOf<ArgumentException>());
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("System.Action Target(System.Action left, System.Action right) { return left += right; }")]
    [TestCase("System.Action Target(System.Action left, System.Action right, bool h) { return left += h ? right : null; }")]
    [TestCase(
        "System.Action Target(System.Action left, System.Action right) { var local = left; ref System.Action alias = ref local; return alias -= right; }"
    )]
    public void DelegateUpdatesOutsideOrdinaryLocalsStayRefused(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("System.Action Target(Box box, System.Action right) { return box.Handler += right; }")]
    [TestCase("System.Action Target(Box box, System.Action right) { return box.Handler -= right; }")]
    [TestCase("System.Action Target(Box box, System.Action right) { var copy = box; return copy.Handler += right; }")]
    public void DelegateFieldUpdatesStoreTheResultAfterTheRuntimeCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public System.Action Handler; }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Single().Arguments.Length, Is.EqualTo(2));
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Single(write => write.IsStore).Region,
            Is.AnyOf(IrWriteRegion.Field, IrWriteRegion.Parameter)
        );
        Assert.That(
            lowered
                .Program.Blocks.Select(block => block.Terminator)
                .OfType<IrThrowInstruction>()
                .Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown),
            Is.True
        );
    }

    [TestCase("void Target(System.Action h) { handler += h; } static System.Action handler;")]
    [TestCase("void Target(System.Action h) { handler -= h; } static System.Action handler;")]
    public void StaticDelegateUpdatesKeepTheReadCallAndWriteInOrder(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var read = instructions.OfType<IrHavocInstruction>()
            .Single(item => IrOperationSites.ReadsStaticField(subject.Factory, item.Operation));
        var call = instructions.OfType<IrCallInstruction>().Single();
        var write = instructions.OfType<IrWriteInstruction>().Single();
        Assert.That(call.Id.Value, Is.GreaterThan(read.Id.Value));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(write.Id.Value, Is.GreaterThan(call.Id.Value));
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Static));
        Assert.That(write.IsStore, Is.False);
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static item => item.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }

    [TestCase("void Target(Box b, System.Action h) { b.Handler += h; }")]
    [TestCase("void Target(Box b, System.Action h) { ref System.Action x = ref b.Other; b.Other += (System.Action)((dynamic)h).GetHandler(ref x); }")]
    public void UnsupportedDelegateTargetsAndArgumentsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public sealed class Box { public volatile System.Action Handler; public System.Action Other; }"
        );

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("int Target(int t, bool h) { t -= h ? 1 : 0; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { t -= h ? 1 : 0; return t; }", 5, false)]
    [TestCase("int Target(int t, bool h) { t += h ? 1 : 2; return t; }", -3, true)]
    [TestCase("int Target(int t, bool h) { t *= h ? 3 : 4; return t; }", 7, false)]
    [TestCase("int Target(int t, bool h) { t /= h ? 2 : 3; return t; }", 100, true)]
    [TestCase("int Target(int t, bool h) { t %= h ? 7 : 4; return t; }", 100, true)]
    [TestCase("int Target(int t, bool h) { t <<= h ? 1 : 2; return t; }", 3, false)]
    [TestCase("int Target(int t, bool h) { t &= h ? 6 : 12; return t; }", 13, true)]
    [TestCase("int Target(int t, bool h) { t |= h ? 6 : 12; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t ^= h ? 6 : 12; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { int u = t + 1; u -= h ? 1 : 0; return u; }", 5, true)]
    [TestCase("int Target(int t, bool h) { int u = t + 1; u += h ? 10 : 20; return u * 2; }", 5, false)]
    [TestCase("int Target(int t, bool h) { var r = (t -= h ? 1 : 0); return r * 10 + t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { return t += h ? 4 : 9; }", 5, false)]
    [TestCase("int Target(int t, bool h) { t += h ? (t = 5) : 0; return t; }", 1, true)]
    [TestCase("int Target(int t, bool h) { t += h ? (t = 5) : 0; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t -= h ? 0 : (t = 100); return t; }", 7, false)]
    [TestCase("int Target(int t, bool h) { int u = t; u += h ? (u = 5) : 0; return u; }", 2, true)]
    [TestCase("int Target(int t, bool h) { t += h ? t : 1; return t; }", 6, true)]
    [TestCase("int Target(int t, bool h) { t *= h ? t + 1 : 2; return t; }", 6, true)]
    [TestCase("int Target(int t, bool h) { int n = 0; t += h ? (n += 1) : (n += 10); return t * 100 + n; }", 3, true)]
    [TestCase("int Target(int t, bool h) { int n = 0; t += h ? (n += 1) : (n += 10); return t * 100 + n; }", 3, false)]
    [TestCase("int Target(int t, bool h) { t += h && t > 2 ? 1 : 0; return t; }", 3, true)]
    [TestCase("int Target(int t, bool h) { t += h || t > 2 ? 1 : 0; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t += h ? (t > 2 ? 10 : 20) : 30; return t; }", 3, true)]
    [TestCase("int Target(int t, bool h) { for (int i = 0; i < 3; i++) { t += h ? i : 1; } return t; }", 4, true)]
    [TestCase("int Target(int t, bool h) { if (h) { t -= t > 3 ? 1 : 2; } return t; }", 4, true)]
    [TestCase("long Target(long t, bool h) { t += h ? 1L : 2L; return t; }", 5, true)]
    [TestCase("uint Target(uint t, bool h) { t += h ? 1u : 2u; return t; }", 5, false)]
    [TestCase("byte Target(byte t, bool h) { t += (byte)(h ? 1 : 2); return t; }", 5, true)]
    [TestCase("short Target(short t, bool h) { t -= (short)(h ? 1 : 2); return t; }", 5, false)]
    [TestCase("int Target(int t, bool h) { int? c = h ? 3 : (int?)null; t -= c ?? 10; return t; }", 20, true)]
    [TestCase("int Target(int t, bool h) { int? c = h ? 3 : (int?)null; t -= c ?? 10; return t; }", 20, false)]
    [TestCase("int Target(int t, bool h) { int? n = t; n += h ? (n = 5) : 1; return n ?? -1; }", 4, true)]
    [TestCase("int Target(int t, bool h) { int? n = t; n += h ? (n = 5) : 1; return n ?? -1; }", 4, false)]
    [TestCase("int Target(int t, bool h) { int? n = null; n += h ? (n = 5) : 1; return n ?? -1; }", 4, true)]
    [TestCase("int Target(int t, bool h) { int? n = t; var r = (n += h ? n : null); return (r ?? -1) * 10 + (n ?? -1); }", 4, false)]
    public void ABranchingCompoundAssignmentRunsLikeTheCompiledCode(string member, int argument, bool flag)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        object[] arguments =
            member.StartsWith("long", StringComparison.Ordinal) ? [(long)argument, flag]
            : member.StartsWith("uint", StringComparison.Ordinal) ? [(uint)argument, flag]
            : member.StartsWith("byte", StringComparison.Ordinal) ? [(byte)argument, flag]
            : member.StartsWith("short", StringComparison.Ordinal) ? [(short)argument, flag]
            : [argument, flag];
        var expected = subject.Invoke([.. arguments]);
        var execution = subject.Execute(lowered, [.. arguments]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase(
        "int Target(bool h) { var a = new byte[2]; a[0] = 1; int i = 0; a[i++] |= h ? (byte)4 : (byte)8; return a[0] * 10 + i; }",
        true
    )]
    [TestCase(
        "int Target(bool h) { var a = new byte[2]; a[0] = 1; int i = 0; a[i++] |= h ? (byte)4 : (byte)8; return a[0] * 10 + i; }",
        false
    )]
    [TestCase("int Target(bool h) { var a = new byte[2]; a[0] = 1; a[0] |= h ? (a[0] = 8) : (byte)16; return a[0]; }", true)]
    [TestCase(
        "int Target(bool h) { var a = new byte[2]; a[0] = 1; var saved = a; a[0] |= h ? (byte)(a = new byte[4]).Length : (byte)16; return saved[0]; }",
        true
    )]
    [TestCase("int Target(bool h) { var a = new byte[2]; a[0] = 5; return a[0] |= h ? (byte)8 : (byte)16; }", false)]
    [TestCase("int Target(bool h) { var a = new int[1]; a[0] = 3; a[0] += h ? (a[0] = 5) : 1; return a[0]; }", true)]
    [TestCase("int Target(bool h) { var a = new int[2]; a[0] = 3; int i = 0; a[i++] += h ? (a[0] = 5) : 1; return a[0] * 10 + i; }", true)]
    [TestCase("int Target(bool h) { var a = new int[1]; a[0] = 3; var saved = a; a[0] += h ? (a = new int[4]).Length : 1; return saved[0]; }", true)]
    public void BranchingArrayUpdatePreservesTheOriginalLocationAndValue(string member, bool flag)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var expected = subject.Invoke([flag]);
        var execution = subject.Execute(lowering, [flag]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [Test]
    public void BranchingByteArrayUpdateChecksTheLocationBeforeTheValue()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(int n, int zero) { byte[] a = n < 0 ? null : new byte[n]; a[0] |= n > 1 ? (byte)4 : (byte)(1 / zero); }",
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [-1, 0]).Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(subject.Execute(lowering, [0, 0]).Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(subject.Execute(lowering, [1, 0]).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
    }

    [TestCase("void Target(byte[] a, bool h) { ref byte x = ref a[0]; a[(int)((dynamic)a).Read(ref x)] |= h ? (byte)4 : (byte)8; }")]
    public void BranchingByteArrayUpdateRejectsUnsupportedLocation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("int Target(int t, bool h) { t /= h ? 0 : 1; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { t %= h ? 0 : 1; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { checked { t += h ? 1 : 2; } return t; }", int.MaxValue, true)]
    [TestCase("int Target(int t, bool h) { checked { t *= h ? 2 : 3; } return t; }", int.MaxValue, false)]
    [TestCase("int Target(int t, bool h) { unchecked { t += h ? 1 : 2; } return t; }", int.MaxValue, true)]
    [TestCase("int Target(int t, bool h) { int? n = h ? t : null; checked { n += h ? 1 : 2; } return n ?? -1; }", int.MaxValue, true)]
    [TestCase("int Target(int t, bool h) { int? n = h ? t : null; checked { n += h ? 1 : 2; } return n ?? -1; }", int.MaxValue, false)]
    [TestCase("int Target(int t, bool h) { int? n = null; n /= h ? 0 : 1; return n ?? -1; }", 4, true)]
    [TestCase("int Target(int t, bool h) { int? n = null; n += h ? 1 / t : 0; return n ?? -1; }", 0, true)]
    public void ABranchingCompoundAssignmentFaultsLikeTheCompiledCode(string member, int argument, bool flag)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var expected = subject.Invoke([argument, flag]);
        var execution = subject.Execute(lowered, [argument, flag]);
        if (expected is Exception exception)
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(
                execution.Exception!.Kind,
                Is.EqualTo(exception is DivideByZeroException ? IrExceptionKind.DivideByZero : IrExceptionKind.Overflow)
            );
        }
        else
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    [Test]
    public void ABranchingCompoundAssignmentRetainsTheNullableResult()
    {
        using var subject = TypedProgramSubject.Create("int? Target(int? t, bool h) { t += h ? 1 : 2; return t; }");
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ABranchingCompoundAssignmentThroughARefLocalReadsTheOriginalValue()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int t, bool h) { int? n = t; ref int? r = ref n; r += h ? (n = 5) : 1; return n ?? -1; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var flag in new[] { true, false })
        {
            var execution = subject.Execute(lowered, [4, flag]);
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ConsumedApproximation, Is.False);
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([4, flag])!)));
        }
    }

    [TestCase("decimal? Target(decimal? t, bool h) { t += h ? 1.5m : 2.5m; return t; }")]
    public void ABranchingCompoundAssignmentOfAnotherTypeIsRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.Lower().IsExact, Is.False);
    }
}
