using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A body that ran out of work is lowered once more with a larger budget, and
// the larger lowering is kept only when it is exact.
public sealed class EnlargedBudgetRetryTests
{
    // Target calls A `calls` times, and A runs `statements` additions, so the
    // expansions cost about calls * statements steps in all.
    private static string Members(int calls, int statements)
    {
        var body = new System.Text.StringBuilder();
        for (var call = 0; call < calls; call++)
        { body.Append("n = A(n); "); }
        var callee = new System.Text.StringBuilder();
        for (var statement = 0; statement < statements; statement++)
        { callee.Append("n = n + 1; "); }
        return "int Target(int n) { " + body + "return n; } static int A(int n) { " + callee + "return n; }";
    }

    private static (bool Exact, bool Exceeded) Direct(TypedProgramSubject subject, int scale)
    {
        var lowered = subject.LowerSourceCallsOnce(scale);
        return (lowered.IsExact, lowered.ConstructionLimitExceeded);
    }

    [TestCase(10, 60)]
    [TestCase(12, 40)]
    public void ABodyThatRunsOutOfWorkLowersExactlyWithALargerBudget(int calls, int statements)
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

    // A body that does not fit even the larger budget stays as the first lowering left it.
    [Test]
    public void ABodyThatRunsOutOfTheLargerBudgetToo()
    {
        using var subject = TypedProgramSubject.Create(Members(300, 200));
        var enlarged = Direct(subject, 8);
        var lowering = subject.LowerSourceCalls();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enlarged.Exact, Is.False);
            Assert.That(enlarged.Exceeded, Is.True);
            Assert.That(lowering.IsExact, Is.False);
            Assert.That(lowering.ConstructionLimitExceeded, Is.True);
        }
    }

    [Test]
    public void ABodyThatFitsTheUsualBudgetIsLoweredOnce()
    {
        using var subject = TypedProgramSubject.Create(Members(3, 10));
        Assert.That(Direct(subject, 1).Exact, Is.True);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.True);
    }
}
