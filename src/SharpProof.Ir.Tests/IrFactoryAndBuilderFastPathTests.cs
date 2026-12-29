using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrFactoryAndBuilderFastPathTests
{
    [Test]
    public void EmptyRuntimeMetadataQueriesReturnEmptyDefaults()
    {
        var factory = new IrFactory();
        var refType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Sample");

        Assert.That(factory.RuntimeTypeTag(refType), Is.Zero);
        Assert.That(factory.TryGetRuntimeConversion(refType, factory.ObjectType, out var converts), Is.False);
        Assert.That(converts, Is.False);
        Assert.That(factory.GetRuntimeConversions(refType), Is.Empty);
    }

    [Test]
    public void CloneValidatedInstructionHandlesNamedElementWriteAndRejectsReturn()
    {
        var factory = new IrFactory();
        var seqType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var arrVar = factory.CreateVariable("a", seqType);
        var op = factory.CreateOperation("write");
        var sourceBuilder = new IrProgramBuilder(factory);
        var srcBlock = sourceBuilder.CreateBlock("entry");
        var lockInstr = sourceBuilder.Lock(srcBlock, op, factory.Variable(arrVar));
        var elemStore = sourceBuilder.ElementStore(srcBlock, op, factory.Variable(arrVar), factory.Integer(0), factory.Integer(1));
        var namedWrite = sourceBuilder.Write(srcBlock, op, IrWriteRegion.Element, factory.Variable(arrVar));
        var ret = sourceBuilder.Return(srcBlock, op);
        _ = sourceBuilder.Build();

        var destBuilder = new IrProgramBuilder(factory);
        var destBlock = destBuilder.CreateCallBodyBlock();
        var clonedLock = destBuilder.CloneValidatedInstruction(destBlock, lockInstr);

        Assert.That(clonedLock, Is.InstanceOf<IrLockInstruction>());

        var clonedElemStore = destBuilder.CloneValidatedInstruction(destBlock, elemStore);

        Assert.That(clonedElemStore, Is.InstanceOf<IrWriteInstruction>());

        var clonedWrite = destBuilder.CloneValidatedInstruction(destBlock, namedWrite);

        Assert.That(clonedWrite, Is.InstanceOf<IrWriteInstruction>());
        Assert.That(((IrWriteInstruction)clonedWrite).Target, Is.EqualTo(factory.Variable(arrVar)));
        Assert.Throws<ArgumentException>((Action)(() => destBuilder.CloneValidatedInstruction(destBlock, ret)));
    }
}
