using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReusedAttemptTests
{
    [Test]
    public void ABodyThatConsultedNoNewFeatureIsLoweredOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { var value = __makeref(n); return n; }");
        var reported = 0;
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { FirstAbstentionObserver = _ => reported++ };

        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.False);
            Assert.That(reported, Is.EqualTo(1));
        }
    }

    [Test]
    public void ALoweringThatWouldReachTheSameAbstentionIsNotRun()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(string n) { var probe = System.Array.Empty<int>(); if (n != null) { var value = __makeref(n); } return Join(n); } "
                + "static string Join(string s) { return s + s + s + s + s; }"
        );
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var prepared = 0;
        var probes = 0;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            _ =>
            {
                prepared++;
                return true;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            method =>
            {
                if (method.Name != "Empty")
                {
                    return null;
                }
                probes++;
                return new(0, _ =>
                    CSharpOperationSemantics.ArrayEmpty(subject.Factory, new RoslynTypeMapper(subject.Factory).GetTypeId(method.ReturnType))
                );
            },
            opaqueCalls: true
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.False);
            Assert.That(prepared, Is.EqualTo(1));
            Assert.That(probes, Is.EqualTo(1));
        }
    }
}
