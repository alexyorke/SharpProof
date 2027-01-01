using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicConstructorStorageTests
{
    [TestCase("Box Target(dynamic value) => new Box((object)value);")]
    [TestCase("Box Target(object value) => new Box(value);")]
    [TestCase("Box Target(string value) => new Box(value);")]
    [TestCase("Box Target() => new Box(null);")]
    public void StaticallySelectedConstructorUsesTheObjectSlot(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            member,
            "public sealed class Box { public object Value; public Box(dynamic value) { Value = value; } }"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        var store = instructions.OfType<IrWriteInstruction>().Last(static write => write.IsFieldStore);
        Assert.That(store.Value!.Type, Is.EqualTo(subject.Factory.ObjectType));
    }

    [Test]
    public void RuntimeDispatchInsideTheConstructorRetainsAllEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "Box Target(object value) => new Box(value);",
            "public sealed class Box { public Box(dynamic value) { value.Run(); } }"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var call = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void AConstructorRequiresAnAdmittedSourceBoundary(bool opaque, bool prepared)
    {
        using var subject = TypedProgramSubject.Create("Box Target(object input) => new Box(input);",
            "public sealed class Box { public Box(dynamic value) { } }");
        var result = RoslynProgramLowering.LowerCandidate(subject.Graph, subject.Context, _ => prepared, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: opaque);
        Assert.That(result.IsExact, Is.EqualTo(prepared), result.Classification.Abstention.ToString());
    }

    [TestCase("Box Target(ref dynamic value) => new Box(ref value);", "ref dynamic value")]
    [TestCase("Box Target(object value) => new Box(value);", "in dynamic value")]
    public void ByReferenceConstructorParametersRemainUnsupported(string member, string parameter)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(parameter);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public Box(" + parameter + ") { } }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
