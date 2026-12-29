using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicCaptureTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void TheNullCheckUsesTheCapturedObjectWithoutCallingTheDynamicBinder(bool missing)
    {
        using var subject = TypedProgramSubject.Create("dynamic Target(dynamic a, dynamic b) => a ?? b;");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var a = new object();
        var b = new object();
        var factory = subject.Factory;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(subject.Context.Parameters[0].Entry, missing
                ? factory.CreateNullValue(factory.ObjectType)
                : factory.CreateReferenceValue(factory.ObjectType, a))
            .Add(subject.Context.Parameters[1].Entry, factory.CreateReferenceValue(factory.ObjectType, b));
        var replay = new IrProgramInterpreter(factory).Execute(result.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(missing ? b : a));
    }

    [TestCase("int Target(dynamic row) => (int)(row.id ?? row.Id);")]
    [TestCase("int Target(dynamic row, bool useFirst) => (int)(useFirst ? row.id : row.Id);")]
    public void MemberReadsAndTheFinalConversionRetainUnknownRuntimeEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EquivalentTo(new[] { "opaque-call:dynamic-get", "opaque-call:dynamic-get", "opaque-call:dynamic-conversion" }));
        Assert.That(calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)), Is.All.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(dynamic row) => (int)(row.id ?? row.Id);", false)]
    [TestCase("dynamic Target(dynamic row, int i) => row.a ?? row.Get(ref i);", true)]
    [TestCase("dynamic Target(dynamic row) => row.a ??= row.b;", true)]
    public void DynamicCaptureDoesNotAdmitUnsupportedOperations(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
