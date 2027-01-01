using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeIntegerComparisonTests
{
    [TestCase("nint", "x < y")]
    [TestCase("nint", "x <= y")]
    [TestCase("nuint", "x > y")]
    [TestCase("nuint", "x >= y")]
    [TestCase("nint", "x + y > y", 2)]
    [TestCase("nint", "x < y + x", 2)]
    public void OrderedComparisonProducesAnUnknownBoolean(string type, string expression, int unknownResults = 1)
    {
        using var subject = TypedProgramSubject.Create($"bool Target({type} x, {type} y) => {expression};");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);

        var results = instructions.OfType<IrHavocInstruction>()
            .Where(static item => item.Origin == IrHavocOrigin.Approximation)
            .SelectMany(static item => item.Variables)
            .Select(variable => subject.Factory.GetVariableInfo(variable).Type)
            .ToArray();
        Assert.That(results, Has.Length.EqualTo(unknownResults));
        Assert.That(results.Count(resultType => resultType == subject.Factory.BooleanType), Is.EqualTo(1));
    }

    [TestCase("bool Target(nint? x, nint? y) => x < y;", false)]
    [TestCase("bool Target(int x, int y) => x > y;", true)]
    [TestCase("nint Target(nint x, nint y) => x + y;", false)]
    [TestCase("bool Target(nint x, nint y) => x == y;", true)]
    public void OtherOperationsKeepTheirOwnRules(string member, bool exact)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.EqualTo(exact));
        if (exact)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions);
            var approximations = instructions.OfType<IrHavocInstruction>().Where(static item => item.Origin == IrHavocOrigin.Approximation);
            Assert.That(approximations, Is.Empty);
        }
    }

    [TestCase("nint Target(nint? value) => value.Value;")]
    [TestCase("nuint Target(nuint? value) => value.Value;")]
    [TestCase("System.IntPtr Target(System.IntPtr? value) => value.Value;")]
    public void AValueReadRetainsThePossibleAbsenceFault(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.Select(block => block.Terminator).OfType<IrThrowInstruction>(), Is.Not.Empty);
    }

    [TestCase("bool Target(nint x, nint? y) => x + y.Value > (x + y).Value;")]
    [TestCase("nint Target(nint? value, nint delta) => (value + delta).Value;")]
    public void UnsupportedOperandStillRefusesTheComparison(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
