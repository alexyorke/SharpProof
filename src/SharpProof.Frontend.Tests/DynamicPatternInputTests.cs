using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicPatternInputTests
{
    [TestCase("bool Target(dynamic value) => value is object item;", false)]
    [TestCase("bool Target(dynamic value) => value is not object item;", true)]
    public void DeclarationPatternsTestTheStoredReferenceForNull(string member, bool negated)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var factory = subject.Factory;
        foreach (var input in new[] { factory.CreateNullValue(factory.ObjectType), factory.CreateReferenceValue(factory.ObjectType, new object()) })
        {
            var variables = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(subject.Context.Parameters.Single().Entry, input);
            var replay = new IrProgramInterpreter(factory).Execute(lowering.Program, variables);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(negated == (input.Payload == null)));
        }
    }

    [TestCase("public dynamic Value;")]
    [TestCase("public dynamic Value { get; set; }")]
    public void DynamicPatternReadsTheStoredField(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create("bool Target(Box b) => b.Value is object;", "public sealed class Box { " + member + " }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>(), Is.Empty);
    }

    [Test]
    public void InterfacePatternsKeepTheRuntimeCastHook()
    {
        using var subject = TypedProgramSubject.Create("bool Target(dynamic value) => value is System.IDisposable item;");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var call = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Is.EqualTo("opaque-call:interface-cast"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }
}
