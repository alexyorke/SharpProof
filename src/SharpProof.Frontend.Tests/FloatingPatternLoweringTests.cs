using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FloatingPatternLoweringTests
{
    [TestCase("int Target(nint p) { return p is 1 ? 1 : 0; }")]
    [TestCase("int Target(nuint p) { return p is > 1 ? 1 : 0; }")]
    [TestCase("int Target(nint p) { return p is not 1 ? 1 : 0; }")]
    [TestCase("int Target(nuint p) { return p is 1 or 2 ? 1 : 0; }")]
    public void OpaqueNumericValuePatternsLowerToUnknownBoolean(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var havocs = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(static item => item.Origin == IrHavocOrigin.Approximation)
            .SelectMany(static item => item.Variables)
            .Select(variable => subject.Factory.GetVariableInfo(variable).Type)
            .ToArray();
        Assert.That(havocs.Count(resultType => resultType == subject.Factory.BooleanType), Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public void FloatingDeclarationPatternDoesNotBecomeExact()
    {
        using var subject = TypedProgramSubject.Create("int Target(double x) { return x is double d ? (int)d : 0; }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("int Target(float? x) { return x is 1.5f ? 1 : 0; }")]
    [TestCase("int Target(decimal? d) { return d is 1.5m ? 1 : 0; }")]
    public void NullableFloatingConstantPatternStillAbstains(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void StringConstantPatternStaysPrecise()
    {
        using var subject = TypedProgramSubject.Create("int Target(string s) { return s is \"a\" ? 1 : 0; }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var approximations = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(static item => item.Origin == IrHavocOrigin.Approximation);
        Assert.That(approximations, Is.Empty);
    }
}
