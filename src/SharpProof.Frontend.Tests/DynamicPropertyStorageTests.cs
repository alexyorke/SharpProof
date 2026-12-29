using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicPropertyStorageTests
{
    [TestCase("void Target(Box b, object value) { b.Value = value; }", "set")]
    [TestCase("void Target(Box b, dynamic value) { b.Value = value; }", "set")]
    [TestCase("void Target(Box b) { b.Value = null; }", "set")]
    [TestCase("Box Target(string[] flags) => new Box { Value = flags };", "set")]
    [TestCase("Box Target(object value) => new Box { Value = value };", "init")]
    public void AutoPropertiesStoreObjectReferences(string member, string setter)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(setter);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public dynamic Value { get; " + setter + "; } }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        // A fresh allocation first initializes its backing field to null.
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsStore).ToArray();
        var field = writes.Select(static write => write.Field!.Value).Distinct().Single();
        Assert.That(writes.Select(static write => write.Value!.Type), Is.All.EqualTo(subject.Factory.ObjectType));
        Assert.That(subject.Factory.GetMemberInfo(field).ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("object Target(object value) { var b = new Box { Value = value }; return b.Value; }")]
    [TestCase("object Target(object value) { var b = new Box(); b.Value = value; return b.Value; }")]
    public void AnAutoPropertyRoundTripsTheSameReference(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public dynamic Value { get; set; } }");
        var input = new object();
        Assert.That(subject.Invoke([input]), Is.SameAs(input));
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var variables = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            subject.Context.Parameters.Single().Entry, subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, input));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, variables);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(input));
    }

    [Test]
    public void VirtualSettersDoNotStoreToTheDeclaredBackingField()
    {
        using var subject = TypedProgramSubject.Create("void Target(Box b, object value) { b.Value = value; }",
            "public class Box { public virtual dynamic Value { get; set; } }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions);
        Assert.That(instructions.OfType<IrWriteInstruction>().Where(static write => write.IsStore), Is.Empty);
    }
}
