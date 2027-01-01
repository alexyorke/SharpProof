using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OpaqueStructReferenceTests
{
    private const string OpaqueCell = "public struct Cell<T> { public int Number; }";

    [TestCase("var a = new Tiny(x); return Tiny.Combine(in a, Tiny.Next(a));")]
    [TestCase("var a = new Tiny(x); return Tiny.Combine(a, a = new Tiny(7));")]
    [TestCase("return Tiny.Combine(new Tiny(x), new Tiny(5));")]
    [TestCase("return new Tiny(x).CombineWith(new Tiny(3));")]
    public void ReadonlyArgumentsToSourceMethodsReplayAsCompiled(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        const string tiny = """
            public readonly struct Tiny {
                public readonly int Number;
                public Tiny(int n) { Number = n; }
                public static int Combine(in Tiny a, in Tiny b) => a.Number * 10 + b.Number;
                public static Tiny Next(in Tiny value) => new Tiny(value.Number + 1);
                public int CombineWith(Tiny other) => Combine(this, other);
            }
            """;
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }", tiny);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var x in new[] { -3, 0, 5 })
        {
            var replay = subject.Execute(lowering, [x]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([x])!)));
        }
    }

    [Test]
    public void ReplacingAnOpaqueFieldInvalidatesAReferenceIntoIt()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Holder holder, ref int number, Cell<int> replacement) { holder.Cell = replacement; }",
            OpaqueCell + " public sealed class Holder { public Cell<int> Cell; }"
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var write = instructions.OfType<IrWriteInstruction>().Single();

        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.Target, Is.InstanceOf<IrVariableTerm>());

        var receiver = ((IrVariableTerm)write.Target!).Variable;
        var holder = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "holder").Current;

        Assert.That(
            receiver == holder
                || instructions
                    .OfType<IrAssignInstruction>()
                    .Any(assign => assign.Target == receiver && assign.Value is IrVariableTerm owner && owner.Variable == holder),
            Is.True
        );
        Assert.That(write.IsStore, Is.False);

        var number = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "number").Current;
        var forgotten = instructions
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables)
            .ToHashSet();

        Assert.That(
            instructions
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == number && assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)),
            Is.True
        );
    }

    [TestCase("void Target(ref Cell<int> value, Cell<int> replacement) { value = replacement; }")]
    [TestCase("void Target(out Cell<int> value, Cell<int> replacement) { value = replacement; }")]
    [TestCase("Cell<int> Target(ref Cell<int> value) => value;")]
    public void RootReferencesCanStoreAndReturnAnOpaqueValue(string member)
    {
        using var subject = TypedProgramSubject.Create(member, OpaqueCell);
        subject.Context.AdmitsReferenceParameters = true;

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void StoreThroughAnOpaqueReferenceInvalidatesAliasedParameters()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell<int> cell, ref int field, Cell<int> replacement) { cell = replacement; }",
            OpaqueCell
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var field = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "field").Current;
        var forgotten = instructions
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables)
            .ToHashSet();

        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
        Assert.That(
            instructions
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == field && assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)),
            Is.True
        );
    }

    [Test]
    public void SourceCalleeSharesTheRootReferenceAndRecordsItsStore()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell<int> value, Cell<int> replacement) { Assign(ref value, replacement); } "
                + "static void Assign(ref Cell<int> value, Cell<int> replacement) { value = replacement; }",
            OpaqueCell
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Any(write => write.Region == IrWriteRegion.Parameter),
            Is.True
        );
    }

    [Test]
    public void OpaqueCallCanObserveTheWholeValue()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell<int> value, IConsumer<Cell<int>> consumer) { consumer.Accept(value); }",
            OpaqueCell + " public interface IConsumer<T> { void Accept(T value); }"
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void OpaqueStructFieldReadsAreUnknownValues()
    {
        using var subject = TypedProgramSubject.Create("int Target(ref Cell<int> value) => value.Number;", OpaqueCell);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Count(havoc => havoc.Origin == IrHavocOrigin.Approximation),
            Is.EqualTo(1)
        );
    }

    private const string ModeledCell =
        "public struct Cell { public int Number; public Cell(int number) { Number = number; } public readonly int Get() => Number; public void Bump() { Number++; } }";

    [TestCase("int Target(ref Cell value) => value.Number;")]
    [TestCase("void Target(ref Cell value, Cell replacement) { value = replacement; }")]
    [TestCase("int Target(ref Cell value, Cell replacement) { value = replacement; return value.Number; }")]
    [TestCase("void Target(out Cell value) { value = default; }")]
    [TestCase("void Target(out Cell value, Cell replacement) { value = replacement; }")]
    [TestCase("bool Target(int x, out Cell value) { if (x < 0) { value = default; return false; } value = new Cell(x); return true; }")]
    [TestCase("int Target(out Cell value, Cell replacement) { value = replacement; return value.Number; }")]
    [TestCase("void Target(out Cell value) { Make(out value); } static void Make(out Cell value) { value = default; }")]
    [TestCase("int Target(bool b, out Cell value, Cell x, Cell y) { value = b ? x : y; return value.Number; }")]
    public void ModeledStructReferencesAreAdmittedAndLowerExactly(string member)
    {
        using var subject = TypedProgramSubject.Create(member, ModeledCell);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.Context.HasScalarSignature, Is.True);

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void StoreThroughAModeledReferenceInvalidatesAliasedParameters()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell cell, ref int field, Cell replacement) { cell = replacement; }",
            ModeledCell
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var field = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "field").Current;
        var forgotten = instructions
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables)
            .ToHashSet();

        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
        Assert.That(
            instructions
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == field && assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)),
            Is.True
        );
    }

    [TestCase("void Target(ref Cell value) => value.Bump();")]
    [TestCase("void Target(ref Cell value) { value.Number = 1; }")]
    [TestCase("int Target(ref Cell value) { ref Cell alias = ref value; return alias.Get(); }")]
    [TestCase("void Target(out Cell value) { value.Number = 1; }")]
    [TestCase("void Target(out Cell value) { value = default; value.Number++; }")]
    [TestCase("void Target(out Cell value) { value = default; value.Bump(); }")]
    [TestCase("void Target(out Cell value) { value = default; Set(ref value.Number); } static void Set(ref int n) { n = 1; }")]
    public void MembersAndStoresThroughAModeledReferenceAbstain(string member)
    {
        using var subject = TypedProgramSubject.Create(member, ModeledCell);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("int Target(int[] a, int i) { ref int r = ref a[i]; r++; r += 2; r = r * 2; return r; }")]
    [TestCase("int Target(int[] a) { ref readonly var r = ref a[0]; return r + Other(r); } static int Other(int v) => v;")]
    [TestCase("int Target(int[] a) { try { ref int r = ref a[0]; r = 1; return r; } finally { a = null; } }")]
    [TestCase("int Target(int[] a, bool b) { ref int r = ref a[0]; r = b ? 1 : 2; return r; }")]
    [TestCase("string Target(string[] a) { ref string r = ref a[0]; return r; }")]
    [TestCase("int Target(int x) { ref int r = ref x; return r; }")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; r = ref a[1]; return r; }")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; ref int s = ref r; return s; }")]
    public void ARefLocalBoundToAScalarElementLowersExactly(string member)
    {
        using var subject = TypedProgramSubject.Create(member, "");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int[] a, bool flag) { ref int r = ref a[0]; if (flag) r = ref a[1]; return r; }")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; Set(ref r); return r; } static void Set(ref int v) => v = 1;")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; return Read(in r); } static int Read(in int v) => v;")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; return Read(r); } static int Read(in int v) => v;")]
    [TestCase("int Target(int[] a) { ref int r = ref a[0]; ref int s = ref r; Set(ref s); return s; } static void Set(ref int v) => v = 1;")]
    public void OtherRefLocalsStayClosed(string member)
    {
        using var subject = TypedProgramSubject.Create(member, "");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("int Target(in Cell value) => value.Number;", ModeledCell)]
    [TestCase("int Target(in Cell value) => value!.Number;", ModeledCell)]
    [TestCase("int Target(ref readonly Cell value) => value.Number;", ModeledCell)]
    [TestCase("Cell<int> Target(ref readonly Cell<int> value) => value;", OpaqueCell)]
    [TestCase("T Target<T>(ref readonly T value) => value;", "")]
    [TestCase("bool Target(ref readonly bool value) => !value;", "")]
    [TestCase("int Target(ref readonly int value) => Other(in value); static int Other(in int item) => item;", "")]
    [TestCase("int Target(in int value) => Other(in value); static int Other(ref readonly int item) => item;", "")]
    [TestCase("Cell<int> Target(in Cell<int> value) => value;", OpaqueCell)]
    [TestCase("T Target<T>(in T value) => value;", "")]
    [TestCase("int Target(in int value) => Other(in value); static int Other(in int item) => item;", "")]
    public void ReadOnlyStructAndTypeParameterReferencesLowerExactly(string member, string type)
    {
        using var subject = TypedProgramSubject.Create(member, type);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.Context.HasScalarSignature, Is.True);

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("in")]
    [TestCase("ref readonly")]
    public void AWriteForgetsAReadOnlyStructReference(string modifier)
    {
        using var subject = TypedProgramSubject.Create($"void Target({modifier} Cell cell, ref int field) {{ field = 1; }}", ModeledCell);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var cell = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "cell").Current;
        var forgotten = instructions
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables)
            .ToHashSet();

        Assert.That(
            instructions
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == cell && assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)),
            Is.True
        );
    }

    [TestCase("int Target(in Cell value) => value.Get();")]
    [TestCase("int Target(ref readonly Cell value) => value.Get();")]
    [TestCase("int Target(ref Cell value) => value.Get();")]
    [TestCase("int Target(out Cell value) { value = default; return value.Get(); }")]
    [TestCase("void Target(in Cell value) => value.Bump();")]
    [TestCase("void Target(ref readonly Cell value) => value.Bump();")]
    public void StructReferencesExpandReadOnlyMembersAndDefensiveCopies(string member)
    {
        using var subject = TypedProgramSubject.Create(member, ModeledCell);
        subject.Context.AdmitsReferenceParameters = true;

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("int Target(ref int? value) => value.GetValueOrDefault();", false)]
    [TestCase("int Target(in int? value) => value.GetValueOrDefault();", false)]
    [TestCase("void Target(out int? value) { value = null; }", true)]
    [TestCase("void Target(out bool? value) { value = true; }", true)]
    [TestCase("void Target(ref int? value) { value++; }", true)]
    [TestCase("void Target(ref int? value) { value ??= 4; }", true)]
    [TestCase("void Target(ref int? value) { value += 1; }", true)]
    [TestCase("void Target(bool flag, out int? value) { value = flag ? 1 : null; }", true)]
    [TestCase("void Target(ref Cell? value) { value = null; }", true)]
    [TestCase("void Target(out Cell? value) { value = default; }", true)]
    [TestCase("int Target(in Cell? value) => value.HasValue ? value.Value.Number : 0;", false)]
    [TestCase("void Target(ref readonly Cell? value) { }", false)]
    [TestCase("int Target(ref Cell? value) => value.GetValueOrDefault().Number;", false)]
    [TestCase("void Target(out Cell? value, bool present, Cell cell) { value = present ? cell : null; }", true)]
    [TestCase("int Target(ref Cell? value, Cell replacement) { var copy = value; value = replacement; return copy.Value.Number; }", true)]
    public void NullableInputsUseWholeValueStorage(string member, bool writes)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ModeledCell);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var stores = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(stores.Any(write => write.Region == IrWriteRegion.Parameter), Is.EqualTo(writes));
    }

    [TestCase("ref Cell Target(ref Cell value) => ref value;", ModeledCell)]
    [TestCase("ref readonly Cell Target(ref readonly Cell value) => ref value;", ModeledCell)]
    [TestCase("ref Cell? Target(ref Cell? value) => ref value;", ModeledCell)]
    [TestCase("ref readonly Cell? Target(in Cell? value) => ref value;", ModeledCell)]
    [TestCase("ref Cell<int> Target(ref Cell<int> value) => ref value;", OpaqueCell)]
    public void StructReferenceReturnsStayRefused(string member, string type)
    {
        using var subject = TypedProgramSubject.Create(member, type);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.Context.HasScalarSignature, Is.False);
    }
}
