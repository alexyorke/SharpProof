using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OpaqueStructReferenceTests
{
    // Generic source structs are not in the modeled-field domain.
    private const string OpaqueCell = "public struct Cell<T> { public int Number; }";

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
            "void Target(ref Cell<int> cell, ref int field, Cell<int> replacement) { cell = replacement; }", OpaqueCell);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var field = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "field").Current;
        var forgotten = instructions.OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables).ToHashSet();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(assign => assign.Target == field &&
            assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)), Is.True);
    }

    [Test]
    public void SourceCalleeSharesTheRootReferenceAndRecordsItsStore()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell<int> value, Cell<int> replacement) { Assign(ref value, replacement); } " +
            "static void Assign(ref Cell<int> value, Cell<int> replacement) { value = replacement; }", OpaqueCell);
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
    }

    [Test]
    public void OpaqueCallCanObserveTheWholeValue()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(ref Cell<int> value, IConsumer<Cell<int>> consumer) { consumer.Accept(value); }",
            OpaqueCell + " public interface IConsumer<T> { void Accept(T value); }");
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void OpaqueStructFieldReadsStillAbstain()
    {
        using var subject = TypedProgramSubject.Create("int Target(ref Cell<int> value) => value.Number;", OpaqueCell);
        subject.Context.AdmitsReferenceParameters = true;
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("int Target(ref Cell value) => value.Number;", "public struct Cell { public int Number; }")]
    [TestCase("int Target(ref int? value) => value.GetValueOrDefault();", "")]
    [TestCase("Cell<int> Target(in Cell<int> value) => value;", OpaqueCell)]
    [TestCase("ref Cell<int> Target(ref Cell<int> value) => ref value;", OpaqueCell)]
    public void ModeledStructsReadonlyReferencesAndReferenceReturnsStayOutsideTheNewAdmission(string member, string type)
    {
        using var subject = TypedProgramSubject.Create(member, type);
        subject.Context.AdmitsReferenceParameters = true;
        Assert.That(subject.Context.HasScalarSignature, Is.False);
    }
}
