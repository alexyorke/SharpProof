using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class EnlargedBudgetRetryTests
{
    private static string Members(int calls, int statements, bool unsupported = false)
    {
        var body = new System.Text.StringBuilder();
        for (var call = 0; call < calls; call++)
        {
            body.Append("n = A(n); ");
        }
        var callee = new System.Text.StringBuilder();
        for (var statement = 0; statement < statements; statement++)
        {
            callee.Append("n = n + 1; ");
        }
        if (unsupported)
        {
            callee.Append("var value = __makeref(n); ");
        }
        return "int Target(int n) { " + body + "return n; } static int A(int n) { " + callee + "return n; }";
    }

    private static (bool Exact, bool Exceeded) Direct(TypedProgramSubject subject, int scale)
    {
        var lowered = subject.LowerSourceCallsOnce(scale);
        return (lowered.IsExact, lowered.ConstructionLimitExceeded);
    }

    [TestCase(10, 60)]
    [TestCase(12, 40)]
    public void ABodyThatNeedsMoreThanOneBudgetLowersExactly(int calls, int statements)
    {
        using var subject = TypedProgramSubject.Create(Members(calls, statements));
        var usual = Direct(subject, 1);
        var enlarged = Direct(subject, 8);
        var lowering = subject.LowerSourceCalls();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usual.Exact, Is.False);
            Assert.That(usual.Exceeded, Is.True);
            Assert.That(enlarged.Exact, Is.True);
            Assert.That(lowering.IsExact, Is.True);
        }
    }

    [Test]
    public void ABodyThatFitsOneBudgetLowers()
    {
        using var subject = TypedProgramSubject.Create(Members(3, 10));

        Assert.That(Direct(subject, 1).Exact, Is.True);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.True);
    }
}
