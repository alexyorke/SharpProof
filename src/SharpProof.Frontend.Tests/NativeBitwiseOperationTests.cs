using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeBitwiseOperationTests
{
    [TestCase("nint Target(nint x, nint y) => x & y;")]
    [TestCase("nuint Target(nuint x, nuint y) => x | y;")]
    [TestCase("nint Target(nint x, nint y) => x ^ y;")]
    [TestCase("nuint Target(nuint x) => ~x;")]
    [TestCase("nint Target(nint x, int count) => checked(x << count);")]
    [TestCase("nuint Target(nuint x, int count) => checked(x >> count);")]
    [TestCase("nint Target(nint x) => x >>> 32;")]
    public void TheResultRetainsTheNativeTypeWithoutSelectingAHostWidth(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrThrowInstruction>(), Is.Empty);
        var havoc = instructions.OfType<IrHavocInstruction>().Single(static item => item.Origin == IrHavocOrigin.Approximation);
        Assert.That(subject.Factory.GetVariableInfo(havoc.Variables.Single()).Type, Is.EqualTo(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("nint Target(nint start, int count) => unchecked(start + count);")]
    [TestCase("nint Target(nint x, nint y) => x + y;")]
    [TestCase("nint Target(nint x, nint y) => x & (y + y);")]
    [TestCase("nint Target(nint x) => ~(x + x);")]
    [TestCase("nuint Target(nuint width, nuint height) => checked(width * height);", true)]
    [TestCase("nint Target(nint x, nint y) => checked(x - y);", true)]
    [TestCase("nint Target(nint x) => checked(-x);", true)]
    [TestCase("nint Target(nint x, nint y) => unchecked(x / y);", true, true)]
    [TestCase("nint Target(nint x, nint y) => x % y;", true, true)]
    [TestCase("nuint Target(nuint x, nuint y) => checked(x / y);", false, true)]
    [TestCase("nuint Target(nuint x, nuint y) => x % y;", false, true)]
    public void NativeArithmeticKeepsThePossibleFaults(string member, bool overflow = false, bool zero = false)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        var faults = instructions.OfType<IrThrowInstruction>().Select(static fault => fault.ExceptionKind).ToArray();
        Assert.That(faults.Contains(IrExceptionKind.Overflow), Is.EqualTo(overflow));
        Assert.That(faults.Contains(IrExceptionKind.DivideByZero), Is.EqualTo(zero));
        Assert.That(instructions.OfType<IrReturnInstruction>().Select(static ret => ret.Value?.Type),
            Does.Contain(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("bool Target(System.IntPtr x) => (x & byte.MaxValue) != 0;")]
    [TestCase("bool Target(nint x) => (x & Flag) != 0; private const nint Flag = 1 << 14;")]
    public void NativeMasksCanBeTestedAgainstZero(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase("nint Target(nint x, nint y) => x & y;", false)]
    [TestCase("nint Target(nint x, nint y) => x + y;", false)]
    [TestCase("nint Target(nint x, nint? y) => x & (y + x).Value;", false)]
    [TestCase("nint Target(nint? x) => ~(x + x).Value;", false)]
    [TestCase("nint? Target(nint? x, nint? y) => x | y;", false)]
    public void LiftedAndUnsupportedOperandsAreNotApproximated(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
