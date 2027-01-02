using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class EquivalenceWitnessValidationTests
{
    private static WorkerEquivalenceWitness CreateWitness(
        string leftOutcome = "true",
        string rightOutcome = "false") => new()
    {
        EquivalenceId = "eq-1",
        LeftCallable = "Subject.Left",
        RightCallable = "Subject.Right",
        LeftOutcome = leftOutcome,
        RightOutcome = rightOutcome,
        Counterexample = "x = 1"
    };

    [Test]
    public void IsEquivalenceWitnessValid_AcceptsDistinctOutcomes()
    {
        Assert.That(
            WorkerProtocolMetadata.IsEquivalenceWitnessValid(CreateWitness("true", "false")),
            Is.True);
    }

    [Test]
    public void IsEquivalenceWitnessValid_RejectsIdenticalOutcomes()
    {
        Assert.That(
            WorkerProtocolMetadata.IsEquivalenceWitnessValid(CreateWitness("true", "true")),
            Is.False);
    }

    [Test]
    public void IsEquivalenceWitnessValid_RejectsOutcomesEqualAfterTrimming()
    {
        Assert.That(
            WorkerProtocolMetadata.IsEquivalenceWitnessValid(CreateWitness(" 0 ", "0")),
            Is.False);
    }
}
