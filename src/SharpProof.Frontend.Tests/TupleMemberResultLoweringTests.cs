using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TupleMemberResultLoweringTests
{
    private const string Types = """
        public readonly struct Entry
        {
            public readonly string Name;
            public readonly System.DateTime Deadline;
        }

        public readonly record struct Record(string Name, int Value);

        public sealed class Cache
        {
            public (int Index, Entry Item) State;
        }

        public interface Data
        {
            Entry Read(int index);
            (int Index, Entry Item) Find(int index);
            Record ReadRecord(int index);
        }
        """;

    [TestCase("void Target(Data data, int i, (int Index, Entry Item) pair) { pair.Item = data.Read(i); }")]
    [TestCase("(int Index, Entry Item) Target(Data data, int i) { var pair = data.Find(i); pair.Item = data.Read(i); return pair; }")]
    [TestCase("void Target(Data data, int i, (int, Record) pair) { pair.Item2 = data.ReadRecord(i); }")]
    [TestCase("void Target((int Index, string Name) row, string label) { row.Name = label; }")]
    [TestCase("void Target((int Count, bool Enabled) row) { row.Count = 7; }")]
    public void AValueCanBeStoredInATuple(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Any(static write => write.Region == IrWriteRegion.Local), Is.True);
    }

    [TestCase("cache.State.Item = data.Read(i);")]
    [TestCase("cache.State.Index = data.Find(i).Index;")]
    public void AClassFieldStoreKeepsTheCallAndTheContainingFieldWrite(string assignment)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Cache cache, Data data, int i) { " + assignment + " }",
            Types,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
        var write = instructions.OfType<IrWriteInstruction>().Single();
        Assert.That(write.Target, Is.Not.Null);
        Assert.That(IrWriteSites.IsObservable(subject.Factory, write), Is.True);
    }

    [TestCase("void Target(Data data, int i, (int, Entry) pair) { pair.Item2 = data.Read(i); }")]
    [TestCase("void Target((int, string) pair) { pair.Item1 = 7; }")]
    public void SourceDefinedTupleStorageKeepsTheRefusal(string member)
    {
        using var subject = TypedProgramSubject.Create(
            member,
            Types + """
                namespace System
                {
                    public struct ValueTuple<T1, T2>
                    {
                        public T1 Item1;
                        public T2 Item2;
                        public ValueTuple(T1 first, T2 second) { Item1 = first; Item2 = second; }
                    }
                }
                """,
            admitsUnknownCalls: true
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("cache.State.Item = Read(x++);")]
    [TestCase("cache.State.Index = x++;")]
    public void TheReceiverFaultPrecedesTheRightHandSide(string assignment)
    {
        using var subject = TypedProgramSubject.Create(
            $$"""
            int Target(int x)
            {
                Cache cache = null;
                try { {{assignment}} }
                catch (System.NullReferenceException) { return x; }
                return -1;
            }
            static Entry Read(int index) => default;
            """,
            Types,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [7]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([7])!)));
    }
}
