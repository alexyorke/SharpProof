using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReferenceReturnAndByRefTests
{
    private const string HelperTypes = """
        public readonly struct Cell
        {
            public readonly int Number;
            public Cell(int number) => Number = number;
        }
        public struct MutableCell
        {
            public int Number;
        }
        public sealed class Box
        {
            public int Value;
            public MutableCell Inner;
            public int value;
        }
        [System.Runtime.CompilerServices.InlineArray(4)]
        public struct InlineFour
        {
            private int _element0;
        }
        public sealed class InlineHolder
        {
            public InlineFour Data;
        }
        """;

    [TestCase("ref int Target() => ref F; static int F;")]
    [TestCase("ref readonly int Target() => ref F; static int F;")]
    [TestCase("ref int Target() { F++; return ref F; } static int F;")]
    [TestCase("ref readonly int Target() { F++; return ref F; } static int F;")]
    [TestCase("ref int Target(Box box) => ref box.Value;")]
    [TestCase("ref readonly int Target(Box box) => ref box.Value;")]
    [TestCase("ref int Target(Box box) => ref box.Inner.Number;")]
    [TestCase("ref int Target(int[] a, int i) => ref a[i];")]
    [TestCase("ref readonly int Target(int[] a, int i) => ref a[i];")]
    [TestCase("ref int Target(int[] a) => ref a[^1];")]
    [TestCase("ref int Target(int[,] a, int i, int j) => ref a[i, j];")]
    [TestCase("ref int Target(MutableCell[] a, int i) => ref a[i].Number;")]
    [TestCase("ref MutableCell Target(MutableCell[] a, long i) => ref a[i];")]
    [TestCase("ref readonly int Target(MutableCell[][] a, long i, long j) => ref a[i][j].Number;")]
    [TestCase("ref int Target(MutableCell[][] a, int i, long j) => ref a[i][j].Number;")]
    [TestCase("ref int Target(MutableCell[][] a, long i, int j) => ref a[i][j].Number;")]
    [TestCase("ref MutableCell[] Target(MutableCell[][] a, long i) => ref a[i];")]
    [TestCase("ref object Target(object[] a, int i) => ref a[i];")]
    [TestCase("ref readonly object Target(object[] a, int i) => ref a[i];")]
    [TestCase("ref int Target(ref int x) => ref x;")]
    [TestCase("ref readonly int Target(in int x) => ref x;")]
    [TestCase("ref readonly int Target(ref readonly int x) => ref x;")]
    [TestCase("ref Cell Target(ref Cell value) => ref value;")]
    [TestCase("ref readonly Cell Target(in Cell value) => ref value;")]
    [TestCase("ref readonly Cell Target(ref readonly Cell value) => ref value;")]
    [TestCase("ref Cell? Target(ref Cell? value) => ref value;")]
    [TestCase("ref readonly Cell? Target(in Cell? value) => ref value;")]
    [TestCase("ref readonly Cell? Target(ref readonly Cell? value) => ref value;")]
    [TestCase("ref T Target<T>(ref T value) => ref value;")]
    [TestCase("ref readonly T Target<T>(in T value) => ref value;")]
    [TestCase("ref int Target(bool flag, ref int a, ref int b) => ref (flag ? ref a : ref b);")]
    [TestCase("ref readonly int Target(bool flag, in int a, in int b) => ref (flag ? ref a : ref b);")]
    [TestCase("ref int Target(bool flag, int[] a, int i, int j) => ref (flag ? ref a[i] : ref a[j]);")]
    [TestCase("ref int Target(bool flag, Box x, Box y) => ref (flag ? x : y).Value;")]
    [TestCase("ref int Target(bool flag, ref MutableCell x, ref MutableCell y) => ref (flag ? ref x : ref y).Number;")]
    [TestCase("ref int Target(int k, ref int a, ref int b, ref int c) => ref (k == 0 ? ref a : ref (k == 1 ? ref b : ref c));")]
    [TestCase("ref int Target(int[] a, int i) { try { return ref a[i]; } finally { F++; } } static int F;")]
    [TestCase("ref int Target(int[] a, int i) => ref Helper(a, i); static ref int Helper(int[] a, int i) => ref a[i];")]
    [TestCase("ref int Target(System.Span<int> s, int i) => ref s[i];")]
    [TestCase("ref readonly int Target(System.ReadOnlySpan<int> s, int i) => ref s[i];")]
    [TestCase("ref int Target(System.Span<int> s) { var e = s.GetEnumerator(); e.MoveNext(); return ref e.Current; }")]
    [TestCase("ref readonly int Target(System.ReadOnlySpan<int> s) { var e = s.GetEnumerator(); e.MoveNext(); ref readonly int r = ref e.Current; e.MoveNext(); return ref r; }")]
    [TestCase("ref int Target() => ref System.Runtime.CompilerServices.Unsafe.NullRef<int>();")]
    [TestCase("ref int Target(ref InlineFour buffer, int i) => ref buffer[i];")]
    [TestCase("ref dynamic Target(ref dynamic value) => ref value;")]
    [TestCase("ref readonly dynamic Target(in dynamic value) => ref value;")]
    [TestCase("ref readonly dynamic Target(ref readonly dynamic value) => ref value;")]
    [TestCase("ref int[][] Target(ref int[][] value) => ref value;")]
    [TestCase("ref readonly int[][] Target(in int[][] value) => ref value;")]
    [TestCase("ref int[][,] Target(ref int[][,] value) => ref value;")]
    [TestCase("ref int[][] Target(int[][][] a, int i) => ref a[i];")]
    [TestCase("ref readonly int[][] Target(int[][][] a, int i) => ref a[i];")]
    [TestCase("ref int[][] Target(bool flag, ref int[][] a, ref int[][] b) => ref (flag ? ref a : ref b);")]
    [TestCase("ref dynamic Target(dynamic[] a, int i) => ref a[i];")]
    [TestCase("ref readonly dynamic Target(dynamic[] a, int i) => ref a[i];")]
    [TestCase("ref int[][] Target(int[][][] a, int i) => ref Helper(a, i); static ref int[][] Helper(int[][][] a, int i) => ref a[i];")]
    [TestCase("ref dynamic Target(dynamic[] a, int i) => ref Helper(a, i); static ref dynamic Helper(dynamic[] a, int i) => ref a[i];")]
    [TestCase("ref dynamic Target() => ref Field; static dynamic Field;")]
    [TestCase("ref int[][] Target() => ref Field; static int[][] Field;")]
    [TestCase("ref int[][] Target() { Field = new int[2][]; return ref Field; } static int[][] Field;")]
    [TestCase("ref readonly int[][] Target() => ref Field; static readonly int[][] Field = new int[2][];")]
    [TestCase("ref dynamic Target(ref dynamic value) { value = null; return ref value; }")]
    [TestCase("ref int[][] Target(ref int[][] x, int[][] y) { x = y; return ref x; }")]
    [TestCase("ref int[][] Target(ref int[][] x) => ref Helper(ref x); static ref int[][] Helper(ref int[][] x) => ref x;")]
    [TestCase("ref readonly int[][] Target(in int[][] x) => ref Helper(in x); static ref readonly int[][] Helper(in int[][] x) => ref x;")]
    [TestCase("ref dynamic Target(ref dynamic x) => ref Helper(ref x); static ref dynamic Helper(ref dynamic x) => ref x;")]
    [TestCase("ref readonly dynamic Target(in dynamic x) => ref Helper(in x); static ref readonly dynamic Helper(in dynamic x) => ref x;")]
    [TestCase("ref dynamic Target(dynamic[] a) => ref a[^1];")]
    [TestCase("ref int[][] Target(int[][][] a) => ref a[^1];")]
    [TestCase("ref int[][] Target(int[][][] a, int i) { ref int[][] r = ref a[i]; return ref r; }")]
    [TestCase("ref int[][] Target(int[][][] a, int i) { ref int[][] rows = ref Pick(a, i); return ref rows; } static ref int[][] Pick(int[][][] a, int i) => ref a[i];")]
    [TestCase("ref readonly int[][] Target() { ref readonly int[][] rows = ref Rows; return ref rows; } static int[][] data; static ref readonly int[][] Rows => ref data;")]
    [TestCase("ref int[][,] Target(ref int[][,] data) { ref int[][,] rows = ref Pick(ref data); return ref rows; } static ref int[][,] Pick(ref int[][,] data) => ref data;")]
    [TestCase("ref int Target(int[] a) { ref int r = ref a[0]; ref int saved = ref r; r = ref a[1]; return ref saved; }")]
    [TestCase("ref dynamic Target(dynamic[] a, int i) { ref dynamic r = ref a[i]; return ref r; }")]
    [TestCase("ref readonly dynamic Target(in dynamic x) { ref readonly dynamic r = ref x; return ref r; }")]
    [TestCase("ref int[][] Target(ref int[][] x, ref int[][] y) { ref int[][] r = ref x; r = ref y; return ref r; }")]
    [TestCase("ref dynamic Target(ref dynamic x, ref dynamic y) => ref Helper(ref x, ref y); static ref dynamic Helper(ref dynamic x, ref dynamic y) { x = null; return ref y; }")]
    [TestCase("ref readonly dynamic Target(in dynamic x) { object copy = x; return ref x; }")]
    [TestCase("ref dynamic Target(ref dynamic x) { object copy = x; return ref x; }")]
    [TestCase("ref readonly dynamic Target(ref readonly dynamic x) { object copy = x; return ref x; }")]
    [TestCase("ref readonly dynamic Target(in dynamic x) { if (x is null) return ref x; return ref x; }")]
    public void ProjectedReferenceReturnsLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.Context.ProjectsReferenceReturn, Is.True);
        Assert.That(subject.Context.Result, Is.Null);

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var returns = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrReturnInstruction>();
        Assert.That(returns.All(static instruction => instruction.Value == null), Is.True);
    }

    [TestCase("ref int Target(ref MutableCell cell) { ref int n = ref cell.Number; return ref n; }")]
    [TestCase("ref readonly int Target(in MutableCell cell) { ref readonly int n = ref cell.Number; return ref n; }")]
    [TestCase("ref readonly int Target(ref MutableCell cell) { ref readonly int n = ref cell.Number; return ref n; }")]
    [TestCase("ref float Target(ref float x) { ref float r = ref x; r++; return ref r; }")]
    [TestCase("int Target(MutableCell cell) { ref int n = ref cell.Number; n++; return cell.Number; }")]
    public void RefLocalStructFieldsRootedAtParametersLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("ref int Target(ref MutableCell cell) { ref int n = ref cell.Number; n++; return ref n; }")]
    [TestCase("int Target(ref MutableCell cell) { ref int n = ref cell.Number; n++; return cell.Number; }")]
    [TestCase("ref int Target(ref MutableCell cell) { ref MutableCell c = ref cell; c.Number++; return ref c.Number; }")]
    [TestCase("ref MutableCell Target(ref MutableCell cell) { ref MutableCell c = ref cell; return ref c; }")]
    [TestCase("ref int Target(bool flag, ref int a, ref int b) { ref int r = ref (flag ? ref a : ref b); return ref r; }")]
    public void WritableRefLocalStructFieldsRootedAtParametersStayUnsupported(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void RefLocalStructFieldRootedAtRefParameterWithoutWritableRootStaysUnsupported()
    {
        using var subject = TypedProgramSubject.Create(
            "ref int Target(ref MutableCell cell) { ref int n = ref cell.Number; return ref n; }",
            HelperTypes
        );
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ScalarFieldWriteThroughRefParameterRootStaysUnsupported()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(ref MutableCell cell) { ref int n = ref cell.Number; n = 7; return cell.Number; }",
            HelperTypes
        );
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void StructTypedFieldRootedAtRefParameterStaysUnsupported()
    {
        using var subject = TypedProgramSubject.Create(
            "ref MutableCell Target(ref Outer o) { ref MutableCell m = ref o.Inner; return ref m; }",
            HelperTypes + "public struct Outer { public MutableCell Inner; }"
        );
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void FloatRefLocalBindWritesTheParameterCurrent()
    {
        using var subject = TypedProgramSubject.Create(
            "ref float Target(ref float x) { ref float r = ref x; r++; return ref r; }"
        );
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var current = subject.Context.Parameters.Single().Current;
        var assignments = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAssignInstruction>().ToArray();
        Assert.That(assignments.Any(assignment => assignment.Target == current), Is.True);
    }

    [TestCase("ref readonly dynamic Target(in dynamic x) { if (x is null) return ref x; return ref x; }")]
    [TestCase("dynamic Target() => default(dynamic);")]
    public void DynamicReadsAndDefaultsStillRequireOpaqueCalls(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void ProjectedReadOnlyDynamicIdentityCopyLowersWithoutOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create(
            "ref readonly dynamic Target(ref readonly dynamic x) { object copy = x; return ref x; }",
            HelperTypes
        );
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        var returns = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrReturnInstruction>();
        Assert.That(returns.All(static instruction => instruction.Value == null), Is.True);
    }

    [Test]
    public void ProjectedReadOnlyDynamicParameterDispatchRetainsAllOpaqueEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "ref readonly dynamic Target(in dynamic x) { x.Mutate(); return ref x; }",
            HelperTypes
        );
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void DefaultLiteralOnUnmodeledStructDoesNotSynthesizeNull()
    {
        using var subject = TypedProgramSubject.Create(
            "OpaqueBox Target() => default;",
            "public struct OpaqueBox { public float Value; }"
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var returned = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrReturnInstruction>().Single(static r => r.Value != null);
        Assert.That(returned.Value, Is.Not.InstanceOf<IrNullTerm>());
        var havocs = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>().ToArray();
        Assert.That(havocs, Is.Not.Empty);
    }

    [Test]
    public void SpecializedGenericDefaultLiteralWritesZeroWithoutOpaqueCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { Clear(ref n); return n; } static void Clear<T>(ref T x) { x = default; }"
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var param = subject.Context.Parameters.Single().Entry;
        var input = System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(param, subject.Factory.CreateIntegerValue(subject.Factory.GetVariableInfo(param).Type, 42));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, input);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(0));
    }

    [TestCase("int Target(ref InlineFour buffer, int index) => buffer[index];", true)]
    [TestCase("int Target(in InlineFour buffer) { int first = buffer[0]; return first; }", true)]
    [TestCase("int Target(InlineHolder owner, int index) => owner.Data[index];", true)]
    [TestCase("int Target(ref InlineFour buffer, int index) => ++buffer[index];", false)]
    [TestCase("void Target(ref InlineFour buffer, int index, bool flag) { buffer[index] = flag ? 1 : 2; }", false)]
    public void InlineArrayReadsRespectStorageUse(string members, bool expected)
    {
        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(expected), lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void LongStructRowAddressesCheckTheFullIndexBeforeAccess()
    {
        using var subject = TypedProgramSubject.Create("ref MutableCell[] Target(MutableCell[][] rows, long index) => ref rows[index];", HelperTypes);
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var rows = subject.Context.Parameters[0].Entry;
        var index = subject.Context.Parameters[1].Entry;
        var arrayType = factory.GetVariableInfo(rows).Type;
        var row = factory.CreateSequenceValue(factory.GetTypeInfo(arrayType).ElementType!.Value, []);
        var input = factory.CreateSequenceValue(arrayType, [row]);
        foreach (var position in new[] { 0L, 1L, -1L, 4294967296L, long.MinValue, long.MaxValue })
        {
            foreach (var is32Bit in new[] { true, false })
            {
                var arguments = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(rows, input).Add(index, subject.Value(index, position));
                var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(is32Bit));
                var replay = new IrProgramInterpreter(factory).Execute(lowering.Program, arguments, 1000, options);
                var overflow = is32Bit && position is < int.MinValue or > int.MaxValue;
                var expected = overflow ? IrExceptionKind.Overflow : position == 0 ? (IrExceptionKind?)null : IrExceptionKind.IndexOutOfRange;
                Assert.That(replay.Status, Is.EqualTo(expected == null ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception));
                Assert.That(replay.Exception?.Kind, Is.EqualTo(expected));
            }
        }
    }

    [TestCase("long")]
    [TestCase("ulong")]
    public void WideIndexAddressProjectionSurvivesSourceExpansion(string type)
    {
        using var subject = TypedProgramSubject.Create(
            $"ref MutableCell Target(MutableCell[] a, {type} i) => ref Read(a, i); " +
            $"static ref MutableCell Read(MutableCell[] a, {type} i) => ref a[i];", HelperTypes);
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind),
            Does.Contain(IrExceptionKind.Overflow).And.Contain(IrExceptionKind.NullReference).And.Contain(IrExceptionKind.IndexOutOfRange));
    }

    [TestCase("values[0] = null;")]
    [TestCase("values[^1] = null;")]
    public void ClearingAReferenceArrayCannotFailTheCovarianceCheck(string body)
    {
        using var subject = TypedProgramSubject.Create("void Target(object[] values) { " + body + " }");
        object[] values = new string[] { "held" };
        Assert.That(subject.Invoke([values]), Is.Null);
        Assert.That(values[0], Is.Null);

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var entry = subject.Context.Parameters.Single().Entry;
        var arrayType = factory.GetVariableInfo(entry).Type;
        var array = factory.CreateSequenceValue(arrayType, [factory.CreateReferenceValue(factory.ObjectType, new object())]);
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, array);
        var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(true));
        var result = new IrProgramInterpreter(factory).Execute(
            lowering.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        var write = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Single(instruction => instruction.Region == IrWriteRegion.Element);
        Assert.That(write.Target, Is.Not.Null);
    }

    [Test]
    public void MutableCovariantArrayReferenceEmitsCompatibilityThrowWhileReadOnlyDoesNot()
    {
        using var mutable = TypedProgramSubject.Create("ref object Target(object[] a, int i) => ref a[i];");
        mutable.Context.AdmitsReferenceParameters = true;
        mutable.Context.ProjectReferenceReturn();
        var mutableLowering = mutable.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(mutableLowering.IsExact, Is.True);
        var mutableThrows = mutableLowering.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Select(static instruction => instruction.ExceptionKind)
            .ToArray();
        Assert.That(mutableThrows, Does.Contain(IrExceptionKind.NullReference));
        Assert.That(mutableThrows, Does.Contain(IrExceptionKind.IndexOutOfRange));
        Assert.That(mutableThrows, Does.Contain(IrExceptionKind.Unknown));

        using var readOnly = TypedProgramSubject.Create("ref readonly object Target(object[] a, int i) => ref a[i];");
        readOnly.Context.AdmitsReferenceParameters = true;
        readOnly.Context.ProjectReferenceReturn();
        var readOnlyLowering = readOnly.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(readOnlyLowering.IsExact, Is.True);
        var readOnlyThrows = readOnlyLowering.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Select(static instruction => instruction.ExceptionKind)
            .ToArray();
        Assert.That(readOnlyThrows, Does.Contain(IrExceptionKind.NullReference));
        Assert.That(readOnlyThrows, Does.Contain(IrExceptionKind.IndexOutOfRange));
        Assert.That(readOnlyThrows, Does.Not.Contain(IrExceptionKind.Unknown));
    }

    [Test]
    public void ClassConditionalFieldReferenceKeepsReceiverNullCheck()
    {
        using var subject = TypedProgramSubject.Create("ref int Target(bool flag, Box x, Box y) => ref (flag ? x : y).Value;", HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True);
        var throws = lowering.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Select(static instruction => instruction.ExceptionKind)
            .ToArray();
        Assert.That(throws, Does.Contain(IrExceptionKind.NullReference));
    }

    [TestCase("ref dynamic Target(ref dynamic x) => ref x;")]
    [TestCase("ref int[][] Target(ref int[][] x) => ref x;")]
    public void ReferenceReturnsWithoutAddressProjectionRemainUnsupported(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.Context.ProjectsReferenceReturn, Is.False);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
    }

    [TestCase("dynamic", true)]
    [TestCase("object[][]", true)]
    [TestCase("int[][]", false)]
    public void ProjectingAnArrayElementAddressRetainsBoundsAndCovarianceChecks(string element, bool covariant)
    {
        ArgumentNullException.ThrowIfNull(element);
        foreach (var readOnly in new[] { false, true })
        {
            var modifier = readOnly ? "ref readonly" : "ref";
            using var subject = TypedProgramSubject.Create($"{modifier} {element} Target({element}[] a, int i) => ref a[i];");
            subject.Context.AdmitsReferenceParameters = true;
            subject.Context.ProjectReferenceReturn();
            var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

            Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
            var faults = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
            Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));
            Assert.That(faults, Does.Contain(IrExceptionKind.IndexOutOfRange));
            Assert.That(faults.Contains(IrExceptionKind.Unknown), Is.EqualTo(covariant && !readOnly));
        }
    }

    [Test]
    public void VolatileFieldReferenceReturnAbstains()
    {
        using var subject = TypedProgramSubject.Create("ref readonly int Target() => ref F; static volatile int F;");
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("dynamic Target(dynamic[] a) => a[^1];", false)]
    [TestCase("void Target(dynamic[] a, dynamic v) { a[^1] = v; }", false)]
    [TestCase("dynamic Target(dynamic[] a, System.Index i) => a[i];", false)]
    [TestCase("int[][] Target(int[][][] a) => a[^1];", false)]
    [TestCase("void Target(int[][][] a, int[][] row) { a[^1] = row; }", false)]
    [TestCase("object[] Target(object[][] a) => a[^1];", false)]
    [TestCase("void Target(object[][] a, object[] row) { a[^1] = row; }", false)]
    [TestCase("dynamic Target(dynamic[] a, long i) => a[i];", false)]
    [TestCase("int[][] Target(int[][][] a, long i) => a[i];", false)]
    [TestCase("int Target(int[] a) => Last(a); static int Last(int[] a) => a[^1];", false)]
    [TestCase("int Target(int[] a) => new Holder(a).Value; sealed class Holder { public int Value; public Holder(int value) { Value = value; } public Holder(int[] a) : this(a[^1]) { } }", false)]
    [TestCase("ref int[][] Target(int[][][] a, long i) => ref a[i];", true)]
    [TestCase("ref readonly int[][] Target(int[][][] a, long i) => ref a[i];", true)]
    [TestCase("ref dynamic Target(dynamic[] a, long i) => ref a[i];", true)]
    [TestCase("ref readonly dynamic Target(dynamic[] a, long i) => ref a[i];", true)]
    [TestCase("ref int[][] Target(int[][][] a) => ref Last(a); static ref int[][] Last(int[][][] a) => ref a[^1];", true)]
    public void UnifiedArrayIndexAccessLowersDynamicJaggedWideAndHelperCases(string members, bool projectReferenceReturn)
    {
        using var subject = TypedProgramSubject.Create(members);
        subject.Context.AdmitsReferenceParameters = true;
        if (projectReferenceReturn)
        { subject.Context.ProjectReferenceReturn(); }

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("int")]
    [TestCase("dynamic")]
    [TestCase("int[][]")]
    public void FromEndArrayAddressChecksNullBeforeEvaluatingOffset(string element)
    {
        using var subject = TypedProgramSubject.Create($"ref {element} Target({element}[] a, ref int seen) => ref a[^(++seen)];");
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var arrayParam = subject.Context.Parameters[0].Entry;
        var seenParam = subject.Context.Parameters[1].Entry;
        var arrayType = factory.GetVariableInfo(arrayParam).Type;
        var elemType = factory.GetTypeInfo(arrayType).ElementType!.Value;
        var oneElem = elemType == factory.IntegerType ? factory.CreateIntegerValue(42) : factory.CreateNullValue(elemType);
        var interpreter = new IrProgramInterpreter(factory);
        var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(false));

        var onNull = interpreter.Execute(lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty
                .Add(arrayParam, factory.CreateNullValue(arrayType))
                .Add(seenParam, subject.Value(seenParam, 0)), 1000, options);
        var onOne = interpreter.Execute(lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty
                .Add(arrayParam, factory.CreateSequenceValue(arrayType, [oneElem]))
                .Add(seenParam, subject.Value(seenParam, 0)), 1000, options);
        var onEmpty = interpreter.Execute(lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty
                .Add(arrayParam, factory.CreateSequenceValue(arrayType, []))
                .Add(seenParam, subject.Value(seenParam, 0)), 1000, options);

        var seenCurrent = subject.Context.Parameters[1].Current;
        Assert.That(onNull.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(onNull.Exception?.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(onNull.GetCurrentValue(seenCurrent)!.Integer, Is.EqualTo(0));
        Assert.That(onOne.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(onOne.GetCurrentValue(seenCurrent)!.Integer, Is.EqualTo(1));
        Assert.That(onEmpty.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(onEmpty.Exception?.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(onEmpty.GetCurrentValue(seenCurrent)!.Integer, Is.EqualTo(1));
    }

    [TestCase("dynamic", true, "^1", "")]
    [TestCase("object[][]", true, "^1", "")]
    [TestCase("int[][]", false, "^1", "")]
    [TestCase("dynamic", true, "idx", ", System.Index idx")]
    [TestCase("object[][]", true, "idx", ", System.Index idx")]
    [TestCase("int[][]", false, "idx", ", System.Index idx")]
    [TestCase("dynamic", true, "i", ", long i")]
    [TestCase("object[][]", true, "i", ", long i")]
    [TestCase("int[][]", false, "i", ", long i")]
    public void UnifiedArrayIndexAddressRetainsBoundsOverflowAndCovarianceChecks(
        string element, bool covariant, string indexExpr, string extraParam)
    {
        foreach (var readOnly in new[] { false, true })
        {
            var modifier = readOnly ? "ref readonly" : "ref";
            using var subject = TypedProgramSubject.Create(
                $"{modifier} {element} Target({element}[] a{extraParam}) => ref a[{indexExpr}];");
            subject.Context.AdmitsReferenceParameters = true;
            subject.Context.ProjectReferenceReturn();
            var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

            Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
            var faults = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
            Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));
            Assert.That(faults, Does.Contain(IrExceptionKind.IndexOutOfRange));
            Assert.That(faults.Contains(IrExceptionKind.Unknown), Is.EqualTo(covariant && !readOnly));
            Assert.That(faults.Contains(IrExceptionKind.Overflow), Is.EqualTo(extraParam.Contains("long", StringComparison.Ordinal)));
        }
    }

    [TestCase("dynamic", true)]
    [TestCase("object[][]", true)]
    [TestCase("int[][]", false)]
    public void FromEndArrayStoreRetainsCovarianceCheck(string element, bool covariant)
    {
        using var subject = TypedProgramSubject.Create($"void Target({element}[] a, {element} value) {{ a[^1] = value; }}");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var faults = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
        Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));
        Assert.That(faults, Does.Contain(IrExceptionKind.IndexOutOfRange));
        Assert.That(faults.Contains(IrExceptionKind.Unknown), Is.EqualTo(covariant));
    }

    [TestCase("int Target(in Cell value) => Other(in value); static int Other(ref readonly Cell c) => c.Number;")]
    [TestCase("int Target(ref readonly Cell value) => Other(in value); static int Other(ref readonly Cell c) => c.Number;")]
    [TestCase("int Target(in int? value) => Other(in value); static int Other(ref readonly int? c) => c ?? 0;")]
    [TestCase("int Target(ref readonly int? value) => Other(in value); static int Other(ref readonly int? c) => c ?? 0;")]
    [TestCase("int Target(ref Cell value) => Other(ref value); static int Other(ref readonly Cell c) => c.Number;")]
    [TestCase("Box Target(in Cell value) => new Box { value = value.Number };")]
    [TestCase("Box Target(ref readonly Cell value) => new Box { value = value.Number };")]
    [TestCase("Box Target(in int? value) => new Box { value = value ?? 0 };")]
    [TestCase("Box Target(in int value) => new Box { value = value };")]
    [TestCase("int Target(in Cell a, ref readonly Cell b, in int? c, out int? d) { d = c; return a.Number + b.Number; }")]
    public void ReadOnlyAndCombinedByRefParametersLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, HelperTypes);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("ref dynamic Target(dynamic[] values) => ref values[0];")]
    [TestCase("ref readonly dynamic Target(dynamic[] values) => ref values[0];")]
    public void ReferenceReturnValueCopyDynamicLowersExactlyWithBoundsChecks(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        subject.Context.CopiesReferenceResult = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var faults = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind).ToArray();
        Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));
        Assert.That(faults, Does.Contain(IrExceptionKind.IndexOutOfRange));
    }

    [TestCase("ref dynamic Target(dynamic[] values) => ref values[0];", true)]
    [TestCase("ref readonly dynamic Target(dynamic[] values) => ref values[0];", true)]
    [TestCase("ref int[][] Target(int[][][] values) => ref values[0];", true)]
    [TestCase("ref readonly int[][] Target(int[][][] values) => ref values[0];", true)]
    [TestCase("ref System.Span<int> Target(ref System.Span<int> value) => ref value;", false)]
    public void CopiesReferenceResultMatchesAdmittedReferenceReturnDomain(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.CopiesReferenceResult = true;
        Assert.That(subject.Context.HasScalarSignature, Is.EqualTo(expected));
    }
}
