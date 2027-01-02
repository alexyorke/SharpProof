using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeCompoundAssignmentTests
{
    [TestCase("nint Target(nint index) => index += 8;")]
    [TestCase("nint Target(nint index, int count) => index += count;")]
    [TestCase("nint Target(nint step) { nint i = 0; i += step; return i; }")]
    [TestCase("nuint Target(nuint x, nuint y) => unchecked(x *= y);")]
    [TestCase("nint Target(nint x, nint y) => checked(x -= y);", true)]
    [TestCase("nuint Target(nuint x, nuint y) => checked(x *= y);", true)]
    [TestCase("nint Target(nint x, nint y) => checked(x += y);", true)]
    [TestCase("nint Target(nint x, nint y) => unchecked(x /= y);", true, true)]
    [TestCase("nuint Target(nuint x, nuint y) => checked(x %= y);", false, true)]
    [TestCase("nint Target(nint x, nint y) => x ^= y;")]
    [TestCase("nuint Target(nuint x, nuint y) => x &= y;")]
    [TestCase("nint Target(nint x, nint y) => x |= y;")]
    [TestCase("nint Target(nint x, int count) => x <<= count;")]
    [TestCase("nuint Target(nuint x, int count) => x >>= count;")]
    [TestCase("nint Target(nint x) => x >>>= 7;")]
    public void ACompoundUpdateKeepsThePossibleArithmeticFaults(string member, bool overflow = false, bool zero = false)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Local), Is.True);
        var faults = instructions.OfType<IrThrowInstruction>().Select(static fault => fault.ExceptionKind).ToArray();
        Assert.That(faults.Contains(IrExceptionKind.Overflow), Is.EqualTo(overflow));
        Assert.That(faults.Contains(IrExceptionKind.DivideByZero), Is.EqualTo(zero));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ACheckedUpdatePreservesArgumentSideEffectsEvenWhenTheWriteIsSkipped(bool overflow)
    {
        using var subject = TypedProgramSubject.Create("nint Target(nint x, nint y, int i) => checked(x += i++ == 0 ? y : x);");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var parameters = subject.Context.Parameters;
        var factory = subject.Factory;
        var type = factory.GetVariableInfo(parameters[0].Entry).Type;
        var before = new object();
        var after = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(parameters[0].Entry, factory.CreateReferenceValue(type, before))
            .Add(parameters[1].Entry, factory.CreateReferenceValue(type, new object()))
            .Add(parameters[2].Entry, subject.Value(parameters[2].Entry, 0));
        var options = new IrProgramReplayOptions(request =>
            factory.GetVariableInfo(request.Variable).Type == factory.BooleanType
                ? factory.CreateBooleanValue(overflow)
                : factory.CreateReferenceValue(type, after));
        var replay = new IrProgramInterpreter(factory).Execute(
            result.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(overflow ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        Assert.That(replay.GetCurrentValue(parameters[0].Current)!.Payload, Is.SameAs(overflow ? before : after));
        Assert.That(replay.GetCurrentValue(parameters[2].Current)!.IntegerNumericValue, Is.EqualTo(System.Numerics.BigInteger.One));
    }

    [TestCase("nint Target(nint x, nint y) => x += y;", false)]
    [TestCase("nint? Target(nint? x, nint? y) => x += y;", true)]
    [TestCase("nint Target(nint x, nint? y) => x += (y + x).Value;", false)]
    public void UnsupportedShapesStillAbstain(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
