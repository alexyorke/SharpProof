using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StructArrayFieldRefLocalTests
{
    private const string Types = """
        public struct Leaf { public int Count; }
        public struct Cell { public Leaf Nested; public int Value; }
        """;

    [TestCase("int Target(Cell[] items, int i) { ref int n = ref items[i].Value; n = 3; return n; }", 1, 2)]
    [TestCase("int Target(Cell[] items, int i) { ref int n = ref items[i].Nested.Count; return n++; }", 1, 3)]
    [TestCase("int Target(Cell[,] items, int i, int j) { ref int n = ref items[i,j].Nested.Count; n += 2; return n; }", 1, 0)]
    [TestCase("int Target(Cell[,] items, int i, int j) { ref readonly int n = ref items[i,j].Nested.Count; return n; }", 0, 0)]
    [TestCase("void Target(Cell[,] items, int i, int j) { ref Leaf leaf = ref items[i,j].Nested; leaf.Count++; }", 1, 0)]
    [TestCase("int Target(Cell[] a, Cell[] b) { ref int n = ref a[0].Value; n = ref b[0].Nested.Count; n++; return n; }", 1, 3)]
    [TestCase("int Target(Cell[] cells, int i) { ref int n = ref cells[i].Value; ref int other = ref n; return other; }", 0, 0)]
    [TestCase("int Target(Cell[] cells, int i) { ref int n = ref cells[i].Value; ref int other = ref n; return other++; }", 1, 2)]
    public void StructElementFieldsCanBindRefLocals(string member, int expectedWrites, int copiedFields)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrWriteInstruction>().ToArray();
        var fresh = instructions.OfType<IrAllocationInstruction>().Where(allocation => subject.Factory.IsValueStructType(allocation.AllocatedType))
            .Select(allocation => allocation.Target).ToHashSet();
        var elements = writes.Where(static write => write.Region == IrWriteRegion.Element).ToArray();
        var fields = writes.Where(static write => write.Region == IrWriteRegion.Field).ToArray();
        Assert.That(elements, Has.Length.EqualTo(expectedWrites));
        Assert.That(elements.All(write => IrWriteSites.IsObservable(subject.Factory, write)), Is.True);
        Assert.That(elements.Count(static write => write.IsElementStore), Is.EqualTo(copiedFields == 0 ? 0 : expectedWrites));
        Assert.That(fields, Has.Length.EqualTo(copiedFields));
        Assert.That(fields.All(write => write.IsFieldStore && !IrWriteSites.IsObservable(subject.Factory, write) &&
            write.Target is IrCastTerm { Operand: IrVariableTerm receiver } && fresh.Contains(receiver.Variable)), Is.True);
    }

    [Test]
    public void BindingEvaluatesIndexesOnceAndRetainsTheOriginalArray()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(Cell[,] cells, Cell[,] other, int row, int col)
            {
                ref int value = ref cells[row++, col++].Nested.Count;
                cells = other;
                value = 3;
                value++;
                return row + col;
            }
            """, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Element).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        var element = subject.Graph.Blocks.SelectMany(static block => block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf()).OfType<IArrayElementReferenceOperation>().Single();
        var captured = ((IrVariableTerm)subject.Context.PinnedOperand(element.ArrayReference)!).Variable;
        Assert.That(captured, Is.Not.EqualTo(subject.Context.Parameters[0].Current));
        var assignments = instructions.OfType<IrAssignInstruction>().ToArray();
        var original = new HashSet<IrVarId> { subject.Context.Parameters[0].Entry };
        foreach (var assignment in assignments)
        {
            if (assignment.Value is IrVariableTerm variable && original.Contains(variable.Variable))
            { original.Add(assignment.Target); }
            else
            { original.Remove(assignment.Target); }
        }
        Assert.That(original, Does.Contain(captured));
        Assert.That(original, Does.Not.Contain(subject.Context.Parameters[0].Current));
        foreach (var parameter in subject.Context.Parameters.Skip(2))
        {
            Assert.That(assignments.Count(assign => assign.Target == parameter.Current), Is.EqualTo(2));
        }
        var faults = instructions.OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
        Assert.That(faults, Is.EquivalentTo(new[] { IrExceptionKind.NullReference, IrExceptionKind.IndexOutOfRange }));
    }

    [Test]
    public void BindingChecksTheIndexBeforeNullAndBounds()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(Cell[] cells, int position)
            {
                ref int value = ref cells[checked(position + 1)].Nested.Count;
            }
            """, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var array = subject.Context.Parameters[0].Entry;
        var index = subject.Context.Parameters[1].Entry;
        var type = factory.GetVariableInfo(array).Type;
        var empty = factory.CreateSequenceValue(type, []);
        var missing = factory.CreateNullValue(type);
        foreach (var (input, position, expected) in new[]
        {
            (missing, int.MaxValue, IrExceptionKind.Overflow),
            (missing, 0, IrExceptionKind.NullReference),
            (empty, 0, IrExceptionKind.IndexOutOfRange)
        })
        {
            var arguments = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(array, input).Add(index, subject.Value(index, position));
            var result = new IrProgramInterpreter(factory).Execute(lowered.Program, arguments);
            Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(result.Exception?.Kind, Is.EqualTo(expected));
        }
    }

    [Test]
    public void VectorWritesRetainTheCapturedArrayAfterReassignment()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(Cell[] cells, Cell[] other, int i)
            {
                ref int value = ref cells[i].Nested.Count;
                cells = other;
                value = 3;
                value++;
            }
            """, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Element).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes.All(static write => write.IsElementStore), Is.True);
        Assert.That(writes[1].Index, Is.EqualTo(writes[0].Index));
        Assert.That(writes[0].Target, Is.TypeOf<IrVariableTerm>());
        Assert.That(writes[1].Target, Is.EqualTo(writes[0].Target));
        Assert.That(((IrVariableTerm)writes[0].Target!).Variable, Is.Not.EqualTo(subject.Context.Parameters[0].Current));
    }

    [TestCase("int Target(Cell[] cells, int i) { ref int n = ref cells[i].Value; ref int other = ref n; Set(ref other); return n; } static void Set(ref int n) => n = 1;")]
    [TestCase("int Target(Cell[] cells, int i) { ref int n = ref cells[i].Value; Set(ref n); return n; } static void Set(ref int n) => n = 1;")]
    [TestCase("int Target(Cell[] cells, bool flag) { ref int n = ref cells[0].Value; if (flag) n = ref cells[1].Value; return n; }")]
    public void UntrackedAliasesStayUnsupported(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
