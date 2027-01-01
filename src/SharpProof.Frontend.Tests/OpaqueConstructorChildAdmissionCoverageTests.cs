using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OpaqueConstructorChildAdmissionCoverageTests
{
    [Test]
    public void ActualExceptionConstructionPreservesArrayCastFaultsAndTypedAllocationControl()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(object value) => new System.ArgumentOutOfRangeException(\"value\", ((int[][])value)[0][0], \"bad\");"
        );
        var actual = subject.Invoke([new[] { new[] { 17 } }]);

        Assert.That(actual, Is.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(((ArgumentOutOfRangeException)actual!).ActualValue, Is.EqualTo(17));
        Assert.That(((ArgumentOutOfRangeException)actual!).ParamName, Is.EqualTo("value"));

        Assert.That(subject.Invoke(["word"]), Is.TypeOf<InvalidCastException>());
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
            .Select(instruction => instruction.ExceptionKind), Does.Contain(IrExceptionKind.InvalidCast));

        using var rejected = TypedProgramSubject.Create(
            "object Target(int value) => new System.ArgumentOutOfRangeException(\"value\", __refvalue(__makeref(value), int), \"bad\");");
        Assert.That(rejected.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);

        using var supported = TypedProgramSubject.Create(
            "object Target(int value) => new System.ArgumentOutOfRangeException(\"value\", value, \"bad\");"
        );
        var supportedActual = supported.Invoke([17]);

        Assert.That(supportedActual, Is.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(((ArgumentOutOfRangeException)supportedActual!).ActualValue, Is.EqualTo(17));
        Assert.That(((ArgumentOutOfRangeException)supportedActual!).ParamName, Is.EqualTo("value"));

        var lowering = supported.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True);
        Assert.That(lowering.ConstructionLimitExceeded, Is.False);

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(2));
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }
}
