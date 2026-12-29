using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeIntegerConversionTests
{
    [TestCase("long Target(nint x) => x;", false)]
    [TestCase("ulong Target(nuint x) => checked((ulong)x);", false)]
    [TestCase("int Target(System.IntPtr x) => (int)(((ulong)x / 64) & 31);", false)]
    [TestCase("ulong Target(System.UIntPtr x) => System.UIntPtr.Size == 4 ? (uint)x : (ulong)x;", false)]
    [TestCase("ulong Target(nint x) => checked((ulong)x);", true)]
    [TestCase("long Target(nuint x) => checked((long)x);", true)]
    [TestCase("int Target(nint x) => checked((int)x);", true)]
    [TestCase("uint Target(nuint x) => checked((uint)x);", true)]
    [TestCase("byte Target(nint x) => unchecked((byte)x);", false)]
    [TestCase("nint Target(int x) => checked((nint)x);", false)]
    [TestCase("nuint Target(ulong x) => checked((nuint)x);", true)]
    [TestCase("nint Target(long x) => checked((nint)x);", true)]
    [TestCase("nuint Target(int x) => checked((nuint)x);", true)]
    [TestCase("nint Target(nuint x) => unchecked((nint)x);", false)]
    public void NativeIntegerCastsKeepTheCheckedOverflowBoundary(string member, bool canOverflow)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static t => t.ExceptionKind == IrExceptionKind.Overflow), Is.EqualTo(canOverflow));
        Assert.That(instructions.OfType<IrReturnInstruction>().Select(static ret => ret.Value?.Type),
            Does.Contain(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("long Target(nint x) => (long)(x + 1);", true)]
    [TestCase("long Target(nint x) => (long)x;", false)]
    [TestCase("long Target(nint? x) => (long)(x + 1);", true)]
    public void ARejectedOperandOrAnExactValueRequirementPreventsTheApproximation(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
