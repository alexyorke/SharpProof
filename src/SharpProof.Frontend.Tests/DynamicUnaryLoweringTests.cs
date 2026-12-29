using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicUnaryLoweringTests
{
    [TestCase("+x", 1)]
    [TestCase("-x", 1)]
    [TestCase("~x", 1)]
    [TestCase("!x", 1)]
    [TestCase("checked(-x)", 1)]
    [TestCase("!!x", 2)]
    public void EachDynamicUnaryOperationMayRunCodeAndThrow(string expression, int expectedCalls)
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var subject = TypedProgramSubject.Create("dynamic Target(dynamic x) => " + expression + ";");

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(expectedCalls));
        foreach (var call in calls)
        {
            var info = subject.Factory.GetMemberInfo(call.Member);
            Assert.That(subject.Factory.GetString(info.Name), Is.EqualTo("opaque-call:dynamic-unary"));
            Assert.That(info.ReturnType, Is.EqualTo(subject.Factory.ObjectType));
            Assert.That(call.Arguments.Single().Type, Is.EqualTo(subject.Factory.ObjectType));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
        var failures = instructions.OfType<IrThrowInstruction>().Count(static thrown => thrown.ExceptionKind == IrExceptionKind.Unknown);
        Assert.That(failures, Is.EqualTo(expectedCalls));
    }

    [Test]
    public void DynamicUnaryPlusCannotBeTreatedAsIdentity()
    {
        using var subject = TypedProgramSubject.Create("dynamic Target(dynamic x) => +x;");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
