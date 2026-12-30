using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicLocalStorageTests
{
    [TestCase("object Target(object input) { dynamic x = input; return x; }")]
    [TestCase("object Target(object input) { dynamic x = (dynamic)input; return x; }")]
    [TestCase("object Target(object input) { dynamic x = (dynamic)null; x = (dynamic)input; return x; }")]
    [TestCase("object Target(object input) { dynamic value = input; if (value is object item) return item; return null; }")]
    [TestCase("object Target(object input) { dynamic x = null; x = input; return (object)x; }")]
    [TestCase("dynamic Target(object input) { dynamic x = input; dynamic y = x; x = null; return y; }")]
    [TestCase("object Target(object input) { dynamic x = input; if (input == null) x = new object(); return x; }")]
    public void ObjectStorageDoesNotInvokeTheRuntimeBinder(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var input = new object();
        Assert.That(subject.Invoke([input]), Is.SameAs(input));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            subject.Context.Parameters.Single().Entry,
            subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, input)
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(input));
    }

    [Test]
    public void AStaticallyBoundCallReturningDynamicStillHasItsEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(string json) { dynamic value = System.Text.Json.JsonSerializer.Deserialize<dynamic>(json, options: null); return value; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetMemberInfo(call.Member).ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("object Target(object input, int i) { dynamic x = input; return x.Read(ref i).Member; }")]
    public void LocalStorageDoesNotEraseRuntimeBinding(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-get" }));
    }
}
