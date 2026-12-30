using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UnsignedStructAddressTests
{
    private const string Types = """
        public struct Cell { public int Number; public int[] Data; }
        public struct Record<T> { public Cell Header; public T Value; }
        """;

    [TestCase("ref Cell Target(Cell[] cells, ulong index) => ref cells[index];")]
    [TestCase("ref readonly Cell Target(Cell[] cells, ulong index) => ref cells[index];")]
    [TestCase("ref Cell Target(Record<int>[] cells, ulong index) => ref cells[index].Header;")]
    [TestCase("ref int Target(Record<int>[] cells, ulong index) => ref cells[index].Value;")]
    [TestCase("ref int Target(Cell[] cells, ulong index) => ref cells[index].Number;")]
    public void UnsignedIndexesProjectOnlyTheAddress(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrReturnInstruction>().All(static instruction => instruction.Value == null), Is.True);
        Assert.That(instructions.OfType<IrWriteInstruction>(), Is.Empty);
    }

    [Test]
    public void UnsignedIndexesCheckNativeOverflowBeforeNullAndBounds()
    {
        using var subject = TypedProgramSubject.Create("ref Cell Target(Cell[] cells, ulong index) => ref cells[index];", Types);
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var array = subject.Context.Parameters[0].Entry;
        var index = subject.Context.Parameters[1].Entry;
        var arrayType = factory.GetVariableInfo(array).Type;
        var cell = factory.CreateReferenceValue(factory.GetTypeInfo(arrayType).ElementType!.Value, new object());
        var cells = factory.CreateSequenceValue(arrayType, [cell]);
        foreach (var input in new[] { cells, factory.CreateNullValue(arrayType) })
        {
            foreach (var is32Bit in new[] { true, false })
            {
                foreach (var position in new[] { 0UL, 1UL, 2147483648UL, 4294967296UL, (ulong)long.MaxValue, 1UL << 63, ulong.MaxValue })
                {
                    var arguments = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(array, input)
                        .Add(index, factory.CreateIntegerValue(factory.GetVariableInfo(index).Type, position));
                    var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(is32Bit));
                    var replay = new IrProgramInterpreter(factory).Execute(lowering.Program, arguments, 1000, options);
                    var maximum = is32Bit ? (ulong)int.MaxValue : (ulong)long.MaxValue;
                    IrExceptionKind? expected = position > maximum ? IrExceptionKind.Overflow
                        : input != cells ? IrExceptionKind.NullReference
                        : position != 0 ? IrExceptionKind.IndexOutOfRange : null;
                    Assert.That(replay.Status, Is.EqualTo(expected == null ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception));
                    Assert.That(replay.Exception?.Kind, Is.EqualTo(expected));
                }
            }
        }
    }
}
