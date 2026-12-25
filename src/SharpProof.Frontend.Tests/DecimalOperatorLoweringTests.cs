using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DecimalOperatorLoweringTests
{
    [TestCase("decimal Target(decimal x, decimal y) => -x * y / 2 % +y - 1;")]
    [TestCase("bool Target(decimal x, decimal y) => x < y || x <= y || x > y || x >= y || x == y || x != y;")]
    [TestCase("bool Target(decimal x) => x is < 0 or > 1 and not 2 || x is 3;")]
    [TestCase("decimal Target(decimal x, int n) { x += n; x -= 1; x *= x; x /= n; x %= 2; x++; --x; return x; }")]
    [TestCase("decimal Target(decimal[] a, int i) { a[i] += 2; ++a[i]; return a[i]++; }")]
    [TestCase("decimal Target(System.Span<decimal> s, int i) { s[i] *= 2; return s[i]--; }")]
    [TestCase("decimal Target(Box b) { b.F += 1; b.F++; b.P -= 2; b.P--; return b.F + b.P; } public sealed class Box { public decimal F; public decimal P { get; set; } }")]
    public void DecimalOperatorsLower(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase("decimal Target(decimal? x) => (-x) ?? 0;")]
    [TestCase("decimal Target(decimal? x) { x++; return x ?? 0; }")]
    [TestCase("decimal Target(decimal? x) { x += 1; return x ?? 0; }")]
    [TestCase("bool Target(decimal? x) => x > 1;")]
    public void LiftedDecimalOperatorsStayUnsupported(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False);
    }
}
