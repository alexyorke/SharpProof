using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FieldCompoundReceiverLoweringTests
{
    private const string Types =
        "public sealed class Box { public int Count; public string Text = \"\"; public System.Action Handler; public Box Inner; public Box() { Inner = this; } } "
        + "public sealed class Holder { public Box Current { get; } public Holder(Box c) { Current = c; } } "
        + "public static class PickBox { public static Box Pick(Box a, Box b, bool h) { return h ? a : b; } }";

    [TestCase("int Target(Box b, int v) { b.Count += v; return b.Count; }")] // parameter receiver (already admitted)
    [TestCase("int Target(Box[] boxes, int v) { boxes[0].Count += v; return boxes[0].Count; }")] // array-element receiver
    [TestCase("int Target(Box[] boxes) { boxes[0].Count++; return boxes[0].Count; }")] // array-element receiver, increment
    [TestCase("int Target(Box a, int v) { a.Inner.Count += v; return a.Inner.Count; }")] // nested-field receiver
    [TestCase("int Target(Holder h, int v) { h.Current.Count += v; return h.Current.Count; }")] // property receiver
    [TestCase("int Target(Box a, Box b, bool h, int v) { PickBox.Pick(a, b, h).Count += v; return h ? a.Count : b.Count; }")] // invocation receiver
    [TestCase("int Target(int v) { HolderBox.Count += v; return HolderBox.Count; } static Box HolderBox = new Box();")] // static-field receiver
    [TestCase("string Target(Box a, string s) { a.Inner.Text += s; return a.Inner.Text; }")] // nested-field receiver, string append
    [TestCase("void Target(Box a, System.Action h) { a.Inner.Handler += h; }")] // nested-field receiver, delegate update
    public void AFieldCompoundThroughAComputedReceiverLowers(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int v) { var a = new Box(); var inner = new Box(); a.Inner = inner; a.Inner.Count += v; return inner.Count; }")]
    [TestCase("int Target(int v) { var a = new Box(); var inner = new Box(); a.Inner = inner; a.Inner.Count += (a.Inner = a).Count + v; return inner.Count * 10 + a.Count + a.Inner.Count; }")]
    [TestCase("int Target(int v) { var h = new Holder(new Box()); h.Current.Count += v; return h.Current.Count; }")]
    [TestCase("int Target(bool h, int v) { var a = new Box(); var b = new Box(); PickBox.Pick(a, b, h).Count += v; return a.Count * 10 + b.Count; }")]
    [TestCase("int Target(int v) { var b = new Box(); b.Count += (b.Count = 5) + v * 0; return b.Count; }")]
    public void AFieldCompoundThroughAComputedReceiverRunsLikeTheCompiledCode(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        ImmutableArray<object> arguments = member.Contains("bool h")
            ? ImmutableArray.Create<object>(true, 3)
            : ImmutableArray.Create<object>(3);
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
