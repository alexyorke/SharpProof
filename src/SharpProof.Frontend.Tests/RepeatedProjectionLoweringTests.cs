using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RepeatedProjectionLoweringTests
{
    [Test]
    public void EachProjectionRetainsItsCallAndFault()
    {
        const int count = 90;
        const string call =
            "source.Provider.CreateQuery<int>(System.Linq.Queryable.Select(source, row => row.Value).Expression).GetEnumerator();";
        using var subject = TypedProgramSubject.Create(
            "void Target(System.Linq.IQueryable<Row> source) { " + string.Concat(Enumerable.Repeat(call, count)) + " }",
            "public sealed class Row { public int Value { get; set; } }",
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var faults = instructions.OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(6 * count));
        Assert.That(faults.Count(static kind => kind == IrExceptionKind.Unknown), Is.EqualTo(6 * count));
        Assert.That(faults.Count(static kind => kind == IrExceptionKind.NullReference), Is.EqualTo(4 * count));
    }
}
