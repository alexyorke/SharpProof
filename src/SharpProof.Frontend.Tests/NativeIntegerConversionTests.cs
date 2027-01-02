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
    [TestCase("int Target(nint x) => checked((int)(x + 1));", true)]
    [TestCase("long Target(nint x) => (long)(x + 1);", false)]
    [TestCase("long Target(nint x) => checked((long)unchecked(x + 1));", false)]
    [TestCase("uint Target(nuint x, nuint y) => unchecked((uint)(x * y));", false)]
    [TestCase("uint Target(nuint x) => checked((uint)x);", true)]
    [TestCase("byte Target(nint x) => unchecked((byte)x);", false)]
    [TestCase("nint Target(int x) => checked((nint)x);", false)]
    [TestCase("nuint Target(ulong x) => checked((nuint)x);", true)]
    [TestCase("nint Target(long x) => checked((nint)x);", true)]
    [TestCase("nuint Target(int x) => checked((nuint)x);", true)]
    [TestCase("nint Target(nuint x) => unchecked((nint)x);", false)]
    [TestCase("Flags Target(nuint x) => checked((Flags)x); public enum Flags : byte { None = 0 }", true)]
    [TestCase("Flags Target(nuint x) => unchecked((Flags)x); public enum Flags : byte { None = 0 }", false)]
    [TestCase("Flags Target(nint x) => checked((Flags)x); public enum Flags : ulong { None = 0 }", true)]
    [TestCase(
        "Flags Target(Data data) => (Flags)data.Value; public enum Flags : ulong { None = 0 } " +
        "public readonly struct Data { public readonly System.IntPtr Value; }",
        false
    )]
    [TestCase("Flags Target(nint x) => checked((Flags)x); public enum Flags : long { None = 0 }", false)]
    [TestCase("nint Target(Flags x) => checked((nint)x); public enum Flags : uint { None = 0 }", true)]
    [TestCase("nuint Target(Flags x) => checked((nuint)x); public enum Flags : ushort { None = 0 }", false)]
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

    [TestCase("nint Target(ulong x) => checked((nint)x);", (ulong)int.MaxValue, false, false)]
    [TestCase("nint Target(ulong x) => checked((nint)x);", (ulong)int.MaxValue + 1, true, false)]
    [TestCase("nint Target(ulong x) => checked((nint)x);", (ulong)long.MaxValue, true, false)]
    [TestCase("nint Target(ulong x) => checked((nint)x);", (ulong)long.MaxValue + 1, true, true)]
    [TestCase("nint Target(long x) => checked((nint)x);", (long)int.MinValue, false, false)]
    [TestCase("nint Target(long x) => checked((nint)x);", (long)int.MinValue - 1, true, false)]
    [TestCase("nuint Target(long x) => checked((nuint)x);", -1L, true, true)]
    [TestCase("nuint Target(long x) => checked((nuint)x);", 0L, false, false)]
    [TestCase("nuint Target(ulong x) => checked((nuint)x);", (ulong)uint.MaxValue, false, false)]
    [TestCase("nuint Target(ulong x) => checked((nuint)x);", (ulong)uint.MaxValue + 1, true, false)]
    [TestCase("nuint Target(ulong x) => checked((nuint)x);", ulong.MaxValue, true, false)]
    [TestCase("nuint Target(Flags x) => checked((nuint)x); public enum Flags : long { None = 0 }", -1L, true, true)]
    [TestCase("nuint Target(Flags x) => checked((nuint)x); public enum Flags : long { None = 0 }", (long)uint.MaxValue + 1, true, false)]
    public void CheckedNativeTargetsReplayBothPointerWidths(string member, object input, bool overflow32, bool overflow64)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(input);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding => subject.Value(binding.Entry, input)
        );
        var factory = subject.Factory;
        foreach (var (is32, overflow) in new[] { (true, overflow32), (false, overflow64) })
        {
            var options = new IrProgramReplayOptions(request =>
            {
                var type = factory.GetVariableInfo(request.Variable).Type;
                return type == factory.BooleanType ? factory.CreateBooleanValue(is32) : factory.CreateReferenceValue(type, new object());
            });
            var replay = new IrProgramInterpreter(factory).Execute(
                result.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
            );
            Assert.That(replay.Status, Is.EqualTo(overflow ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        }
    }

    [TestCase("long Target(nint x) => (long)x;", false)]
    [TestCase("long Target(nint? x) => (long)(x + 1);", false)]
    [TestCase("Flags Target(nint x) => (Flags)x; public enum Flags : long { None = 0 }", false)]
    public void ARejectedOperandOrAnExactValueRequirementPreventsTheApproximation(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }

    [TestCase("long Target(nint? x) => (long)(x + 1);", new[] { "Unknown" })]
    [TestCase("nint? Target(nint? x, nint? y) => unchecked(x + y);", new string[0])]
    [TestCase("nint? Target(nint? x, nint? y) => unchecked(x - y);", new string[0])]
    [TestCase("nint? Target(nint? x, nint? y) => unchecked(x * y);", new string[0])]
    [TestCase("nuint? Target(nuint? x, nuint? y) => unchecked(x + y);", new string[0])]
    [TestCase("nint? Target(nint? x, int shift) => x << shift;", new string[0])]
    [TestCase("nuint? Target(nuint? x, int shift) => x >>> shift;", new string[0])]
    [TestCase("nint? Target(nint? x, nint? y) => x & y;", new string[0])]
    [TestCase("bool Target(nint? x, nint? y) => x < y;", new string[0])]
    [TestCase("bool Target(nint? x, nint? y) => x == y;", new string[0])]
    [TestCase("nint? Target(nint? x) => +x;", new string[0])]
    [TestCase("nint? Target(nint? x) => ~x;", new string[0])]
    [TestCase("nuint? Target(nuint? x) => ~x;", new string[0])]
    [TestCase("nint? Target(nint? x) => unchecked(-x);", new string[0])]
    [TestCase("nint? Target(nint? x, nint? y) => checked(x + y);", new[] { "Overflow" })]
    [TestCase("nuint? Target(nuint? x, nuint? y) => checked(x - y);", new[] { "Overflow" })]
    [TestCase("nint? Target(nint? x, nint? y) => checked(x * y);", new[] { "Overflow" })]
    [TestCase("nint? Target(nint? x) => checked(-x);", new[] { "Overflow" })]
    [TestCase("nuint? Target(nuint? x, nuint? y) => x / y;", new[] { "DivideByZero" })]
    [TestCase("nuint? Target(nuint? x, nuint? y) => x % y;", new[] { "DivideByZero" })]
    [TestCase("nint? Target(nint? x, nint? y) => x / y;", new[] { "DivideByZero", "Overflow" })]
    [TestCase("nint? Target(nint? x, nint? y) => x % y;", new[] { "DivideByZero", "Overflow" })]
    public void LiftedNativeIntegerOpsPreserveExactFaults(string member, string[] expectedFaults)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expectedFaults);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var actualFaults = result.Program.Blocks
            .Select(static block => block.Terminator)
            .OfType<IrThrowInstruction>()
            .Select(static thrown => thrown.ExceptionKind.ToString())
            .Distinct()
            .ToArray();
        Assert.That(actualFaults, Is.EquivalentTo(expectedFaults));
    }
}
