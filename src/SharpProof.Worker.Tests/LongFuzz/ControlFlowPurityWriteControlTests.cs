using NUnit.Framework;

namespace SharpProof.Worker.Test.LongFuzz;

[TestFixture]
public sealed class ControlFlowPurityWriteControlTests
{
    [Test]
    public async Task StaticWriteRemainsObserved()
    {
        var session = await LongFuzzSession.CreateAsync("control-flow-purity-write", 0, 1);
        var body = new ControlFlowLongFuzzTests.GeneratedBody("state-write", "State = x;");

        await ControlFlowLongFuzzTests.RunCaseAsync(session, 3_250_105, "pure-int", body);

        var counts = session.Counts;

        Assert.That(counts.GetValueOrDefault("outcome:Refuted"), Is.EqualTo(1));
        Assert.That(counts.GetValueOrDefault("refuted-unwitnessed"), Is.Zero);
        Assert.That(session.Hits, Is.Zero);
    }
}
