using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConditionalHandlerLoweringTests
{
    [TestCase("""bool Target(System.Span<byte> buffer, int x) => System.Text.Unicode.Utf8.TryWrite(buffer, System.Globalization.CultureInfo.InvariantCulture, $"x = {x}!", out var written);""")]
    [TestCase("""bool Target(System.Span<char> buffer, string x) => System.MemoryExtensions.TryWrite(buffer, $"x = {x}!", out var written);""")]
    public void HandlersPreserveTheConstructorGuardAndTheOutput(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var capture = subject.Graph.Blocks.Select(block => block.BranchValue)
            .OfType<IFlowCaptureReferenceOperation>().Single(reference => reference.Type == null);
        var gate = subject.Context.Capture(capture.Id, null);
        Assert.That(subject.Factory.GetVariableInfo(gate).Type, Is.EqualTo(subject.Factory.BooleanType));

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var guard = instructions.OfType<IrBranchInstruction>().Single(branch =>
            branch.Condition is IrVariableTerm value && value.Variable == gate);
        var unknown = instructions.OfType<IrHavocInstruction>().Single(item => item.Variables.Contains(gate));
        Assert.That(unknown.Id.Value, Is.LessThan(guard.Id.Value));
        Assert.That(guard.WhenFalse, Is.Not.EqualTo(guard.WhenTrue));

        var calls = instructions.OfType<IrCallInstruction>().OrderBy(call => call.Id.Value).ToArray();
        var firstAppend = calls.First(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
            .Contains("AppendLiteral", StringComparison.Ordinal));
        Assert.That(firstAppend.Id.Value, Is.GreaterThan(guard.Id.Value));
        var output = subject.Context.Variables.Single(binding => binding.Symbol.Name == "written").Variable;
        var write = instructions.OfType<IrAssignInstruction>().Single(item =>
            item.Id.Value > calls[^1].Id.Value && item.Target == output);
        Assert.That(write.Value, Is.InstanceOf<IrVariableTerm>());
        var temporary = ((IrVariableTerm)write.Value).Variable;
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(item => item.Id.Value > calls[^1].Id.Value &&
            item.Id.Value < write.Id.Value && item.Variables.Contains(temporary)), Is.True);
    }

    [Test]
    public void ExplicitHandlerConstructionDoesNotClaimACompilerOwnedOutput()
    {
        using var subject = TypedProgramSubject.Create(
            """bool Target(System.Span<char> buffer) { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out bool success); return success; }""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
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
}
