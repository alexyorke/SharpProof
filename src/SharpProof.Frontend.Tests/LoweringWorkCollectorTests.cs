using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LoweringWorkCollectorTests
{
    [Test]
    public void DisabledCollectorIsAbsentAndRegionSpendStillWorksWithoutIt()
    {
        Assert.That(LoweringWorkCollector.Current, Is.Null);
        var work = new TotalRegionWork(TestContext.CurrentContext.CancellationToken);
        Assert.That(() => work.Spend(), Throws.Nothing);
        Assert.That(LoweringWorkCollector.Current, Is.Null);
    }

    [Test]
    public void ActivatedCollectorAttributesRegionAndBudgetSpendPerLine()
    {
        var collector = new LoweringWorkCollector("Fixture.cs", 3, "Hot", "Fixture");
        using (collector.Activate())
        {
            var work = new TotalRegionWork(TestContext.CurrentContext.CancellationToken);
            work.Spend();
            work.Spend();
            collector.SetCurrentLocation("Fixture.cs", 7);
            var budget = new LoweringWorkBudget(TestContext.CurrentContext.CancellationToken);
            Assert.That(budget.Spend(5), Is.True);
        }

        Assert.That(LoweringWorkCollector.Current, Is.Null);
        Assert.That(collector.TotalSpent, Is.EqualTo(7));
        var lines = collector.SnapshotLines().ToDictionary(static line => line.Line);
        Assert.That(lines[3].Spent, Is.EqualTo(2));
        Assert.That(lines[7].Spent, Is.EqualTo(5));
        Assert.That(LoweringWorkCollector.Budget, Is.EqualTo(32768));
    }
}
