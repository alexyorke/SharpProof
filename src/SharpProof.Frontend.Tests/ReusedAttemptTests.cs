using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of a body that is not exact tries its callees again with the newest
// features refused. A try that refuses nothing the first one consulted does what the
// first one did, so its result is reused and the lowering is not run a second time.
public sealed class ReusedAttemptTests
{
    // The body abstains at an anonymous object and consults no callee feature, so the
    // second attempt would repeat the first, and the first abstention is reported once.
    [Test]
    public void ABodyThatConsultedNoNewFeatureIsLoweredOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { var value = new { N = n }; return n; }");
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
}
