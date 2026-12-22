using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of a body that is not exact tries its callees again with the newest
// features refused. A try that refuses nothing the first one consulted does what the
// first one did, so its result is reused and the lowering is not run a second time.
public sealed class ReusedAttemptTests
{
    // The body abstains at a `__makeref` and consults no callee feature, so the
    // second attempt would repeat the first, and the first abstention is reported once.
    [Test]
    public void ABodyThatConsultedNoNewFeatureIsLoweredOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { var value = __makeref(n); return n; }");
        var reported = 0;
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { FirstAbstentionObserver = _ => reported++ };

        var lowered = RoslynProgramLowering.LowerCandidate(subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.False);
            Assert.That(reported, Is.EqualTo(1));
        }
    }

    // The body abstains before its callee consults the long concatenation, so a lowering
    // that refuses it would reach the same abstention: the callee is prepared once.
    [Test]
    public void ALoweringThatWouldReachTheSameAbstentionIsNotRun()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(string n) { if (n != null) { var value = __makeref(n); } return Join(n); } " +
            "static string Join(string s) { return s + s + s + s + s; }");
        var prepared = 0;

        var lowered = RoslynProgramLowering.LowerCandidate(subject.Graph, subject.Context, _ => { prepared++; return true; }, null,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.False);
            Assert.That(prepared, Is.EqualTo(1));
        }
    }
}
