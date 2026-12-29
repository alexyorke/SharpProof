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
    [TestCase("ref int Target() => ref System.Runtime.CompilerServices.Unsafe.NullRef<int>();")]
    [TestCase("ref int Target(ref InlineFour buffer, int i) => ref buffer[i];")]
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
    public void UnsupportedReferenceReturnTypesAreNotProjected(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.Context.ProjectsReferenceReturn, Is.False);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
    }

    [Test]
    public void VolatileFieldReferenceReturnAbstains()
    {
        using var subject = TypedProgramSubject.Create("ref readonly int Target() => ref F; static volatile int F;");
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.ProjectReferenceReturn();

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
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
}
