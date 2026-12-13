using System;
using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrSurfaceCoverageTests
{
    [Test]
    public void EvidenceAndOperationsKeepWhatTheyWereGiven()
    {
        var factory = new IrFactory();
        var operation = factory.CreateOperation("op");

        Assert.That(new IrExceptionInfo(IrExceptionKind.Overflow, "detail").Detail, Is.EqualTo("detail"));
        Assert.That(factory.GetOperationInfo(operation).Id, Is.EqualTo(operation));
        Assert.That(IrExceptionKindFacts.FromException(new InvalidCastException()), Is.EqualTo(IrExceptionKind.InvalidCast));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => IrOpaqueCallSite.ScalarExceptionInitialization("Unknown")));
    }

    [Test]
    public void ANamedElementWriteNeedsAnArrayItCanRead()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        builder.SetEntry(entry);
        var site = factory.CreateOperation("write");
        var number = factory.CreateVariable("number", factory.IntegerType);
        var array = factory.CreateVariable("array", factory.GetOrCreateSequenceType(factory.IntegerType));

        Assert.Throws<ArgumentException>((Action)(() => builder.Write(entry, site, IrWriteRegion.Element, factory.Variable(number))));

        builder.Write(entry, site, IrWriteRegion.Element, factory.Variable(array));
        builder.Return(entry, site);
        var result = new IrProgramInterpreter(factory).Execute(builder.Build(), ImmutableDictionary<IrVarId, IrValue>.Empty);

        Assert.That(result.Status, Is.Not.EqualTo(IrProgramExecutionStatus.Returned));
    }
}
