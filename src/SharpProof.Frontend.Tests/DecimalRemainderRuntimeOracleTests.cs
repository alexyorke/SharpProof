using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DecimalRemainderRuntimeOracleTests
{
    [Test]
    public void DecimalRemainderNeverOverflowsOnRuntime()
    {
        var tiny = 0.0000000000000000000000000001m;
        decimal[] dividends = [decimal.MaxValue, decimal.MinValue, decimal.MaxValue / 2m, 1m, 0m, 1234567890123456789012345678m];
        decimal[] divisors = [0.5m, tiny, 1m, decimal.MaxValue, 0.1m, 3m];
        foreach (var a in dividends)
        {
            foreach (var b in divisors)
            {
                decimal ignored;
                try
                {
                    ignored = a % b;
                }
                catch (OverflowException)
                {
                    Assert.Fail($"{a} % {b} threw OverflowException");
                    throw;
                }
            }
        }
    }

    [Test]
    public void DecimalDivideDoesOverflowOnRuntime()
    {
        var max = decimal.MaxValue;
        var half = 0.5m;
        var one = 1m;
        var zero = 0m;
        Assert.Throws<OverflowException>(() => { _ = max / half; });
        Assert.Throws<DivideByZeroException>(() => { _ = one % zero; });
    }
}
