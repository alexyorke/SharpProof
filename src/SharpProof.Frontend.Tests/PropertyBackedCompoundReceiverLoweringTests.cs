using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PropertyBackedCompoundReceiverLoweringTests
{
    private const string Types =
        "public sealed class Box { public int CountProp { get; set; } public double DoubleProp { get; set; } public decimal DecimalProp { get; set; } public int? MaybeProp { get; set; } public string TextProp { get; set; } = \"\"; public Box Inner; public Box() { Inner = this; } } "
        + "public sealed class Holder { public Box Current { get; } public Holder(Box c) { Current = c; } } "
        + "public struct SV { public int N { get; set; } } "
        + "public sealed class H2 { public SV S; } "
        + "public static class PickBox { public static Box Pick(Box a, Box b, bool h) { return h ? a : b; } }";

    [TestCase("int Target(Box b, int v) { b.CountProp += v; return b.CountProp; }")] // control: parameter receiver
    [TestCase("int Target(Box[] boxes, int v) { boxes[0].CountProp += v; return boxes[0].CountProp; }")] // array-element receiver
    [TestCase("int Target(Box[] boxes) { boxes[0].CountProp++; return boxes[0].CountProp; }")] // inc, array-element receiver
    [TestCase("int Target(Box a, int v) { a.Inner.CountProp += v; return a.Inner.CountProp; }")] // nested-field receiver
    [TestCase("int Target(Box a) { a.Inner.CountProp++; return a.Inner.CountProp; }")] // inc, nested-field receiver
    [TestCase("int Target(Holder h, int v) { h.Current.CountProp += v; return h.Current.CountProp; }")] // property receiver
    [TestCase("int Target(Box a, Box b, bool h, int v) { PickBox.Pick(a, b, h).CountProp += v; return h ? a.CountProp : b.CountProp; }")] // invocation receiver
    [TestCase("string Target(Box[] boxes, string s) { boxes[0].TextProp += s; return boxes[0].TextProp; }")] // string append, array receiver
    [TestCase("double Target(Box[] boxes, double v) { boxes[0].DoubleProp += v; return boxes[0].DoubleProp; }")] // double compound, array receiver
    [TestCase("decimal Target(Box[] boxes, decimal v) { boxes[0].DecimalProp += v; return boxes[0].DecimalProp; }")] // decimal compound, array receiver
    [TestCase("double Target(Box a, double v) { a.Inner.DoubleProp += v; return a.Inner.DoubleProp; }")] // double compound, nested receiver
    [TestCase("int? Target(Box[] boxes) { boxes[0].MaybeProp++; return boxes[0].MaybeProp; }")] // lifted inc, array receiver
    [TestCase("int Target(SV s, int v) { s.N += v; return s.N; }")] // struct auto-prop, local struct receiver (control)
    public void PropertyBackedCompoundThroughComputedReceiversLowers(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(H2[] hs, int v) { hs[0].S.N += v; return hs[0].S.N; }")]
    [TestCase("int Target(H2[] hs) { hs[0].S.N++; return hs[0].S.N; }")]
    [TestCase("int Target(H2[] hs, bool h) { int i = 0; hs[i++].S.N += h ? 1 : 2; return i; }")]
    public void IndexedStructReceiversStoreTheContainingField(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var write = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Single(instruction => IrWriteSites.IsObservable(subject.Factory, instruction));
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.IsFieldStore, Is.True);
        Assert.That(write.Target, Is.TypeOf<IrCastTerm>());
    }

    [TestCase("int Target(int v) { var a = new Box(); var inner = new Box(); a.Inner = inner; a.Inner.CountProp += v; return inner.CountProp; }")]
    [TestCase("int Target(int v) { var a = new Box(); var inner = new Box(); var other = new Box(); a.Inner = inner; a.Inner.CountProp += (a.Inner = other).CountProp + v; return inner.CountProp * 10 + other.CountProp; }")]
    [TestCase("int Target(bool h, int v) { var a = new Box(); var b = new Box(); PickBox.Pick(a, b, h).CountProp += v; return a.CountProp * 10 + b.CountProp; }")]
    public void PropertyBackedCompoundThroughComputedReceiversRunsLikeTheCompiledCode(string member)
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
