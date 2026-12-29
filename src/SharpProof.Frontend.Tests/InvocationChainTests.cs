using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class InvocationChainTests
{
    [Test]
    public void LongStringChainLowersEachInvocationOnce()
    {
        // GenerateSlug in the pinned Piranha corpus chains 633 string replacements.
        const int count = 633;
        var chain = string.Concat(Enumerable.Repeat(".Replace(\"a\", \"b\")", count));
        using var subject = TypedProgramSubject.Create($"string Target(string text) => text{chain};");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var faults = instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(count));
        Assert.That(faults.Count(static kind => kind == IrExceptionKind.NullReference), Is.EqualTo(count));
        Assert.That(faults.Count(static kind => kind == IrExceptionKind.Unknown), Is.EqualTo(count));
    }

    [Test]
    public void ReferenceChainPreservesArgumentOrder()
    {
        const int count = 270;
        var chain = string.Concat(Enumerable.Range(0, count).Select(static index => $".Append({index})"));
        using var subject = TypedProgramSubject.Create($"string Target(System.Text.StringBuilder builder) => builder{chain}.ToString();");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var arguments = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>().Where(static call => call.Arguments.Length == 1)
            .Select(static call => ((IrIntegerTerm)call.Arguments.Single()).Value);
        Assert.That(arguments, Is.EqualTo(Enumerable.Range(0, count)));
    }

    [Test]
    public void NestedArgumentStillHitsTheDepthGuard()
    {
        var nested = string.Concat(Enumerable.Repeat("System.Math.Abs(", 260)) + "index" + new string(')', 260);
        using var subject = TypedProgramSubject.Create($"string Target(string text, int index) => text.Trim().Substring({nested}).Trim();");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
    }
}
