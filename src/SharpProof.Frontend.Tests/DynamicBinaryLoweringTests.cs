using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicBinaryLoweringTests
{
    [TestCase("x + 1")]
    [TestCase("2 - x")]
    [TestCase("x * x")]
    [TestCase("x / 0")]
    [TestCase("x % 7")]
    [TestCase("x == null")]
    [TestCase("null != x")]
    [TestCase("x < 4")]
    [TestCase("x >= x")]
    [TestCase("x & 1")]
    [TestCase("2 | x")]
    [TestCase("x ^ x")]
    [TestCase("x << 1")]
    [TestCase("x >> 1")]
    [TestCase("checked(x + 1)")]
    public void DynamicBinaryOperatorsCarryAnUnknownResultEffectsAndException(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var subject = TypedProgramSubject.Create("dynamic Target(dynamic x) => " + expression + ";");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var info = subject.Factory.GetMemberInfo(call.Member);
        Assert.That(subject.Factory.GetString(info.Name), Is.EqualTo("opaque-call:dynamic-binary"));
        Assert.That(info.ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(call.Arguments, Has.Length.EqualTo(2));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static thrown => thrown.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("object Target(object input) { dynamic x = input; return x + 1; }")]
    [TestCase("bool Target(object input) { dynamic x = input; return x == null; }")]
    [TestCase("bool Target(dynamic x) => x == null;")]
    [TestCase("void Target(out dynamic result, dynamic value) { result = value + 1; }")]
    public void BinaryDispatchPreservesEffectsAcrossStorageAndConversions(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(item =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(item.Member).Name) == "opaque-call:dynamic-binary"
        );
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void LeftOperandIsSavedBeforeTheRightOperandWritesIt()
    {
        using var subject = TypedProgramSubject.Create("dynamic Target(int n, dynamic x) => n + ((n = 5) * x);");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        // Follow copies through the builder's temporaries until the inner
        // multiplication. Only the outer addition should see the original n.
        var n = subject.Context.Parameters[0];
        var original = new HashSet<IrVarId> { n.Entry };
        foreach (var assign in instructions.TakeWhile(i => i != calls[0]).OfType<IrAssignInstruction>())
        {
            if (assign.Value is IrVariableTerm source && original.Contains(source.Variable))
            { original.Add(assign.Target); }
            else
            { original.Remove(assign.Target); }
        }
        Assert.That(original, Does.Not.Contain(n.Current));
        Assert.That(original, Does.Contain(((IrVariableTerm)calls[1].Arguments[0]).Variable));
    }

    [Test]
    public void WithoutOpaqueCallsDynamicBindingIsUnsupported()
    {
        using var subject = TypedProgramSubject.Create("dynamic Target(dynamic x) => x + 1;");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
