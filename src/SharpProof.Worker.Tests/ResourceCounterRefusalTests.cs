using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ResourceCounterRefusalTests
{
    [Test]
    public void ACounterThatRunsBackwardsLeavesTheCostUnmeasured()
    {
        long consumed = 5;
        var budget = new MethodResourceBudget(null, 10, 100);
        var tracked = budget.TrackConsumption(() => consumed);
        consumed = 8;
        var whileTracked = budget.TryMeasureResourceCount();
        tracked.Dispose();
        tracked.Dispose();
        var after = budget.TryMeasureResourceCount();
        using var backwards = budget.TrackConsumption(() => consumed);
        consumed = 1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileTracked, Is.EqualTo(3));
            Assert.That(after, Is.EqualTo(3), "a counter is added once");
            Assert.That(budget.TryMeasureResourceCount(), Is.Null);
            consumed = 8;
        }
    }

    // A probe that cannot run leaves the scalar fault unobserved.
    [Test]
    public void AProbeThatCannotRunObservesNothing()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("ready", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var site = factory.CreateOperation(IrOpaqueCallSite.ScalarExceptionInitialization("MathAbsInt32"));
        var instruction = builder.Havoc(builder.CreateBlock(), site, IrHavocKind.Variables, IrHavocOrigin.Approximation, variable);
        var request = new IrHavocRequest(instruction.Id, site, variable, 0, IrHavocOrigin.Approximation);

        var result = PassiveCallableVcPlan.ObserveScalarExceptionInitialization(factory, request, static _ =>
            throw new TypeInitializationException("MathAbsInt32", null)
        );

        Assert.That(result, Is.Null);
    }
}
