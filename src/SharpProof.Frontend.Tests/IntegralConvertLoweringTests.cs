using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class IntegralConvertLoweringTests
{
    [TestCase("int Target(short value) => System.Convert.ToInt32(value);", "System_Int16", 0)]
    [TestCase("byte Target(int value) => unchecked(System.Convert.ToByte(value));", "System_Int32", 2)]
    [TestCase("sbyte Target(ushort value) => System.Convert.ToSByte(value);", "System_UInt16", 1)]
    [TestCase("short Target(bool value) => System.Convert.ToInt16(value);", "System_Boolean", 0)]
    [TestCase("ushort Target(char value) => System.Convert.ToUInt16(value);", "System_Char", 0)]
    [TestCase("char Target(int value) => System.Convert.ToChar(value);", "System_Int32", 2)]
    [TestCase("uint Target(long value) => System.Convert.ToUInt32(value);", "System_Int64", 2)]
    [TestCase("ulong Target(uint value) => System.Convert.ToUInt64(value);", "System_UInt32", 0)]
    [TestCase("ulong Target(long value) => System.Convert.ToUInt64(value);", "System_Int64", 1)]
    [TestCase("long Target(ulong value) => System.Convert.ToInt64(value);", "System_UInt64", 1)]
    public void PrimitiveConversionsPreserveInitializationAndCheckedBounds(string member, string primitive, int bounds)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var readiness = instructions.OfType<IrHavocInstruction>()
            .Select(havoc => IrOpaqueCallSite.IntegralConvertInitializationPrimitive(subject.Factory, havoc.Operation));
        Assert.That(readiness, Does.Contain(primitive));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Static), Is.EqualTo(1));
        var faults = instructions.OfType<IrThrowInstruction>().Select(static fault => fault.ExceptionKind).ToArray();
        Assert.That(faults.Count(static fault => fault == IrExceptionKind.Overflow), Is.EqualTo(bounds));
        Assert.That(faults.Count(static fault => fault == IrExceptionKind.Unknown), Is.EqualTo(bounds + 1));

        var effects = instructions.OfType<IrCallInstruction>().Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation));
        var initialization = IrOpaqueCallEffects.All & ~IrOpaqueCallEffects.Writes;
        var resource = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient, int.MaxValue);
        Assert.That(effects.Count(effect => effect == initialization), Is.EqualTo(1));
        Assert.That(effects.Count(effect => effect == resource), Is.EqualTo(bounds));
        Assert.That(instructions.OfType<IrReturnInstruction>().Select(static ret => ret.Value?.Type),
            Does.Contain(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("char Target(bool value) => System.Convert.ToChar(value);")]
    [TestCase("int Target(double value) => System.Convert.ToInt32(value);")]
    [TestCase("byte Target(object value) => System.Convert.ToByte(value);")]
    [TestCase("int Target(string value) => System.Convert.ToInt32(value, 16);")]
    [TestCase("double Target(Shade value) => System.Convert.ToDouble(value);", "public enum Shade { Red = 1 }")]
    public void OtherOverloadsDoNotAcquirePrimitiveReadiness(string member, string additionalSource = "")
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        var sites = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>();
        Assert.That(sites.Any(havoc => IrOpaqueCallSite.IntegralConvertInitializationPrimitive(subject.Factory, havoc.Operation) != null),
            Is.False);
    }

    [TestCase("int Target(Shade value) => System.Convert.ToInt32(value);", "System_Int32", "public enum Shade { Red = 1 }")]
    [TestCase("long Target(LongShade value) => System.Convert.ToInt64(value);", "System_Int64", "public enum LongShade : long { Red = 1 }")]
    [TestCase("int Target(ByteShade value) => System.Convert.ToInt32(value);", "System_Byte", "public enum ByteShade : byte { Red = 1 }")]
    [TestCase("byte Target(Shade value) => System.Convert.ToByte(value);", "System_Int32", "public enum Shade { Red = 1 }")]
    public void EnumConversionsUseUnderlyingPrimitiveReadiness(string member, string primitive, string additionalSource)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(primitive);
        ArgumentNullException.ThrowIfNull(additionalSource);

        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var readiness = instructions.OfType<IrHavocInstruction>()
            .Select(havoc => IrOpaqueCallSite.IntegralConvertInitializationPrimitive(subject.Factory, havoc.Operation));
        Assert.That(readiness, Does.Contain(primitive));
    }

    [Test]
    public void EnumConversionReplaysUnderlyingValueAndCheckedOverflow()
    {
        using var subject = TypedProgramSubject.Create(
            "byte Target(Shade value) => System.Convert.ToByte(value);",
            "public enum Shade { Red = 1 }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var parameter = subject.Context.Parameters.Single().Entry;
        var parameterType = subject.Factory.GetVariableInfo(parameter).Type;
        var options = new IrProgramReplayOptions(_ => subject.Factory.CreateBooleanValue(false));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
                parameter, subject.Factory.CreateIntegerValue(parameterType, 2)),
            5000,
            options
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(2L));

        var overflow = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
                parameter, subject.Factory.CreateIntegerValue(parameterType, 300)),
            5000,
            options
        );
        Assert.That(overflow.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(overflow.Exception?.Kind, Is.EqualTo(IrExceptionKind.Overflow));
    }
}
