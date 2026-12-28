using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FloatingArrayMutationAdmissionCoverageTests
{
    [TestCase("++")]
    [TestCase(" += 1m")]
    public void ActualLiftedDecimalArrayMutationKeepsIntegerMutationClosure(string mutation)
    {
        System.ArgumentNullException.ThrowIfNull(mutation);

        using var subject = TypedProgramSubject.Create(
            "bool Target(decimal?[] values) { values[0]" + mutation + "; return values[0] == 2m; }"
        );
        decimal?[] values = [1m];

        Assert.That(subject.Invoke([values]), Is.True);
        Assert.That(values[0], Is.EqualTo(2m));

        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.False);
        Assert.That(result.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedMutation));
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }
}
