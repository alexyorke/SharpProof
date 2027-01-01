using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class EnumValueLoweringTests
{
    private const string Enums =
        "public enum Small : byte { A = 1, B = 200 } "
        + "[System.Flags] public enum Flags { None = 0, A = 1, B = 2, C = 4 } "
        + "public enum Wide : uint { Low = 0, High = 0xFFFFFFFF } "
        + "public enum Signed : sbyte { Min = -128, Zero = 0 } "
        + "public enum Half : ushort { Top = 0x8000 }";

    [TestCase("int Target(int x) { var e = (Small)x; return e == Small.B ? 1 : 0; }", 200, 1)]
    [TestCase("int Target(int x) { var e = (Small)x; return e == Small.B ? 1 : 0; }", 456, 1)]
    [TestCase("int Target(int x) { var e = (Small)x; return e != Small.A ? 1 : 0; }", 257, 0)]
    [TestCase("int Target(int x) => (int)(Small)x;", -56, 200)]
    [TestCase("int Target(int x) { var f = (Flags)x; f |= Flags.C; return (int)(f & ~Flags.A); }", 3, 6)]
    [TestCase("int Target(int x) => ((Flags)x & Flags.B) != 0 ? 1 : 0;", 2, 1)]
    [TestCase("int Target(int x) => ((Flags)x ^ Flags.A) == Flags.None ? 1 : 0;", 1, 1)]
    [TestCase("int Target(int x) => (Wide)x < Wide.High ? 1 : 0;", -1, 0)]
    [TestCase("int Target(int x) => (Wide)x > Wide.Low ? 1 : 0;", -1, 1)]
    [TestCase("int Target(int x) => (Signed)x < Signed.Zero ? 1 : 0;", 128, 1)]
    [TestCase("int Target(int x) { switch ((Flags)x) { case Flags.A: return 10; case Flags.B: return 20; default: return 0; } }", 2, 20)]
    [TestCase("int Target(int x) => (Flags)x is Flags.C ? 1 : 0;", 4, 1)]
    [TestCase("int Target(int x) { Flags f = default; return f == Flags.None ? x : -x; }", 7, 7)]
    [TestCase("int Target(int x) => (int)~(Small)x;", 1, 254)]
    [TestCase("int Target(int x) => (int)~(Signed)x;", -128, 127)]
    [TestCase("int Target(int x) => (int)~(Signed)x;", 5, -6)]
    [TestCase("int Target(int x) => ~(Small)x == Small.A ? 1 : 0;", 254, 1)]
    [TestCase("int Target(int x) => (int)~(Half)x;", 0x8000, 0x7FFF)]
    [TestCase("int Target(int x) => (int)((Small)x + 1);", 255, 0)]
    [TestCase("int Target(int x) => (int)((Small)x - Small.A);", 0, 255)]
    [TestCase("int Target(int x) { var e = (Small)x; e++; return (int)e; }", 255, 0)]
    [TestCase("int Target(int x) { var e = (Small)x; e += 1; return (int)e; }", 255, 0)]
    [TestCase("int Target(int x) { var e = (Signed)x; return (int)e-- * 1000 + (int)e; }", -128, -127873)]
    [TestCase("int Target(int x) { var e = (Half)x; e -= 1; return (int)e; }", 0, 65535)]
    public void EnumValuesReplayLikeTheRuntime(string members, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Enums);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("int Target(int x) => (int)checked((Small)x);", 300)]
    [TestCase("int Target(int x) => checked((int)(Wide)x);", -1)]
    [TestCase("int Target(int x) => checked((int)unchecked((Wide)x));", -1)]
    [TestCase("int Target(int x) { checked { return (int)(Signed)x; } }", 200)]
    [TestCase("int Target(int x) => (int)checked((Small)x + 1);", 255)]
    [TestCase("int Target(int x) => checked((Signed)x - Signed.Min);", 0)]
    [TestCase("int Target(int x) { var e = (Signed)x; checked { e--; } return (int)e; }", -128)]
    [TestCase("int Target(int x) { var e = (Half)x; checked { e -= 1; } return (int)e; }", 0)]
    public void CheckedEnumOperationsOverflowLikeTheRuntime(string members, int input)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Enums);

        Assert.That(subject.Invoke([input]), Is.TypeOf<System.OverflowException>());

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.Not.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.Overflow));
    }

    [TestCase("int Target(int x) => unchecked((int)(Wide)x);", -1, -1)]
    [TestCase("int Target(int x) => checked((int)unchecked((Small)x));", 300, 44)]
    public void UncheckedEnumConversionWrapsLikeTheRuntime(string members, int input, int expected)
    {
        EnumValuesReplayLikeTheRuntime(members, input, expected);
    }

}
