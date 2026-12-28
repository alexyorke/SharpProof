using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ValueChangingConversionLoweringTests
{
    [TestCase("int Target(double x) => (int)x;")]
    [TestCase("int Target(float x) => checked((int)x);")]
    [TestCase("long Target(double x) => (long)(x * 2);")]
    [TestCase("char Target(double x) => (char)x;")]
    [TestCase("System.DayOfWeek Target(double x) => (System.DayOfWeek)x;")]
    [TestCase("double Target(System.DayOfWeek x) => (double)x;")]
    [TestCase("byte Target(decimal x) => unchecked((byte)x);")]
    [TestCase("decimal Target(double x) => (decimal)x;")]
    [TestCase("float Target(double x) => (float)x;")]
    [TestCase("double Target(decimal x) => (double)x;")]
    [TestCase("int Target(double? x) => (int)x;")]
    [TestCase("int? Target(double x) => (int?)x;")]
    [TestCase("int Target(decimal? x) => (int)(x * x);")]
    public void ValueChangingConversionsLower(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    // A native integer and an operand that does not lower stay refused.
    [TestCase("int Target(nint x) => (int)x;")]
    [TestCase("int Target(nint x) => (int)(x + 1);")]
    public void OtherConversionsStayUnsupported(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.False);
    }
}
