using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CapturedCompoundReceiverLoweringTests
{
    private const string Types =
        "public sealed class Box { public int Count; public Box Inner; public Box() { Inner = this; } } "
        + "public struct SV { public int N; } "
        + "public sealed class H2 { public SV S; } "
        + "public static class PickBox { public static int Calls; public static Box Pick(Box a, Box b, bool h) { Calls++; return h ? a : b; } } "
        + "public sealed class Picker { public int Calls; public Box Pick(Box a, Box b, bool h) { Calls++; return h ? a : b; } }";

    // Branching RHS forces a flow capture of the compound target.
    [TestCase("int Target(Box b, bool h) { b.Count += h ? 1 : 2; return b.Count; }", true)] // control: captured simple (parameter) receiver
    [TestCase("int Target(Box[] boxes, bool h) { boxes[0].Count += h ? 1 : 2; return boxes[0].Count; }", true)] // captured array-element receiver
    [TestCase("int Target(Box a, bool h) { a.Inner.Count += h ? 1 : 2; return a.Inner.Count; }", true)] // captured nested-field receiver
    [TestCase("int Target(Box a, Box b, bool f, bool h) { PickBox.Pick(a, b, f).Count += h ? 1 : 2; return f ? a.Count : b.Count; }", true)] // captured invocation receiver
    [TestCase("int Target(Box[] boxes, bool h, int v) { boxes[0].Count += v; return boxes[0].Count; }", true)] // control: non-branching (no capture)
    [TestCase("int Target(Box[] boxes, bool h) { int i = 0; boxes[i++].Count += h ? 1 : 2; return boxes[0].Count; }", true)] // captured, index side effect (lowering only)
    [TestCase("int Target(bool h) { HolderBox.Count += h ? 1 : 2; return HolderBox.Count; } static Box HolderBox = new Box();", true)] // captured static-field receiver
    [TestCase("int Target(H2[] hs, bool h) { hs[0].S.N += h ? 1 : 2; return hs[0].S.N; }", false)] // negative: struct-field place
    public void CapturedComputedReceiverFieldCompoundClassification(string member, bool expectExactAfterFix)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(expectExactAfterFix), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(Box[] boxes, bool h) { System.Func<int> f = () => { boxes[0].Count += h ? 1 : 2; return boxes[0].Count; }; return f(); }")]
    [TestCase("int Target(Box[] boxes, bool h) { int Local() { boxes[0].Count += h ? 1 : 2; return boxes[0].Count; } return Local(); }")]
    public void CapturedComputedReceiverInClosureClassification(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(bool f, bool h) { var a = new Box(); var b = new Box(); var picker = new Picker(); picker.Pick(a, b, f).Count += h ? 1 : 2; return a.Count * 100 + b.Count * 10 + picker.Calls; }")]
    [TestCase("int Target(bool h) { var a = new Box(); var inner = new Box(); var other = new Box(); a.Inner = inner; a.Inner.Count += h ? (a.Inner = other).Count + 1 : 2; return inner.Count * 100 + other.Count * 10 + a.Inner.Count; }")]
    [TestCase("int Target(bool h) { var a = new Box(); var inner = new Box(); a.Inner = inner; a.Inner.Count += h ? 1 : 2; return inner.Count; }")]
    public void CapturedComputedReceiverFieldCompoundRunsLikeTheCompiledCode(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        ImmutableArray<object> arguments = member.Contains("bool f")
            ? ImmutableArray.Create<object>(true, true)
            : ImmutableArray.Create<object>(true);
        var expected = subject.Invoke(arguments);
        var execution = subject.Execute(lowered, arguments);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, CultureInfo.InvariantCulture)))
        );
    }
}
