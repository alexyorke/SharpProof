using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OpaqueConstructorParameterAdmissionTests
{
    [TestCase("bool Target(System.Span<char> buffer) { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out var success); return success; }")]
    [TestCase("void Target(System.Span<char> buffer) { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out _); }")]
    [TestCase("bool Target(System.Span<byte> buffer) { _ = new System.Text.Unicode.Utf8.TryWriteInterpolatedStringHandler(1, 1, buffer, null, out var success); return success; }")]
    public void MetadataConstructorAdmitsOutParameters(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    [Test]
    public void MetadataConstructorWithOutParameterInvalidatesTargetLocal()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(System.Span<char> buffer) { bool success = true; _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out success); return success; }");

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var output = subject.Context.Variables.Single(binding => binding.Symbol.Name == "success").Variable;
        var write = instructions.OfType<IrAssignInstruction>().Single(item =>
            item.Id.Value > call.Id.Value && item.Target == output);
        Assert.That(write.Value, Is.InstanceOf<IrVariableTerm>());
        var temporary = ((IrVariableTerm)write.Value).Variable;
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(item =>
            item.Id.Value > call.Id.Value && item.Id.Value < write.Id.Value && item.Variables.Contains(temporary)), Is.True);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(item =>
            item.Id.Value > call.Id.Value && item.Region == IrWriteRegion.Local), Is.True);
    }

    [TestCase("bool Target(System.Span<char> buffer) { bool success = true; try { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out success); } catch (System.Exception) { } return success; }")]
    [TestCase("bool Target(System.Span<char> buffer, bool[] flags) { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out flags[0]); return flags[0]; }")]
    public void MetadataConstructorRejectsUnvalidatedOutTargets(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }
}
