using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class AllocationStorageBoundaryTests
{
    [TestCase(0, false, true)]
    [TestCase(1, false, true)]
    [TestCase(1, true, false)]
    [TestCase(2, false, true)]
    [TestCase(3, false, false)]
    public void FreshArrayResultAllowsOnlyTheAllocationAndItsLocalCopies(int copies, bool initialize, bool expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateSequenceType(factory.GetOrCreateSequenceType(factory.IntegerType));
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var site = factory.CreateOperation();
        var source = factory.CreateVariable("allocation", type);
        builder.Allocate(block, site, type, source, factory.Integer(1));
        for (var index = 0; index < copies; index++)
        {
            var copy = factory.CreateVariable("copy" + index, type);
            if (initialize)
            {
                builder.Assign(block, site, copy, factory.Null(type));
            }
            builder.Assign(block, site, copy, factory.Variable(source));
            source = copy;
        }
        var result = factory.CreateVariable("result", type);
        builder.Assign(block, site, result, factory.Variable(source));
        builder.Return(block, site, factory.Variable(result));

        Assert.That(builder.Build().HasFreshArrayResult(result), Is.EqualTo(expected));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void FreshArrayResultRejectsInputsAndReassignments(bool reassign, bool nullValue)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateSequenceType(factory.GetOrCreateSequenceType(factory.IntegerType));
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var site = factory.CreateOperation();
        var input = factory.CreateVariable("input", type);
        var source = factory.CreateVariable("local", type);
        var result = factory.CreateVariable("result", type);
        if (reassign)
        {
            builder.Allocate(block, site, type, source, factory.Integer(1));
        }
        builder.Assign(block, site, source, nullValue ? factory.Null(type) : factory.Variable(input));
        builder.Assign(block, site, result, factory.Variable(source));
        builder.Return(block, site, factory.Variable(result));

        Assert.That(builder.Build().HasFreshArrayResult(result), Is.False);
    }

    [Test]
    public void AnArrayLengthRequiresStorageBeforeAnInstructionCanBeAppended()
    {
        var factory = new IrFactory();
        var sequence = factory.GetOrCreateSequenceType(factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();

        var error = Assert.Throws<ArgumentException>(
            (Action)(() => builder.Allocate(block, factory.CreateOperation(), sequence, length: factory.Integer(1)))
        );
        Assert.That(error!.ParamName, Is.EqualTo("length"));
    }

    [Test]
    public void ArrayStorageMustHaveTheActualAllocatedSequenceType()
    {
        var factory = new IrFactory();
        var sequence = factory.GetOrCreateSequenceType(factory.IntegerType);
        var scalar = factory.CreateVariable("scalar", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();

        var error = Assert.Throws<ArgumentException>(
            (Action)(() => builder.Allocate(block, factory.CreateOperation(), sequence, scalar, factory.Integer(1)))
        );
        Assert.That(error!.ParamName, Is.EqualTo("target"));
    }

    [Test]
    public void ValidOwnedArrayStorageReplaysItsInitializedContents()
    {
        var factory = new IrFactory();
        var sequence = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", sequence);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var allocation = builder.Allocate(block, factory.CreateOperation(), sequence, array, factory.Integer(1));

        Assert.That(allocation.Target, Is.EqualTo(array));
        builder.Return(block, factory.CreateOperation(), factory.SequenceAccess(factory.Variable(array), factory.Integer(0)));
        var result = new IrProgramInterpreter(factory).Execute(builder.Build());

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ReturnValue!.Integer, Is.Zero);
    }
}
