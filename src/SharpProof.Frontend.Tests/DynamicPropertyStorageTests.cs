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
        var write = instructions.OfType<IrWriteInstruction>().Single(static write => write.IsStore);
        Assert.That(write.Value!.Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(subject.Factory.GetMemberInfo(write.Field!.Value).ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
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
