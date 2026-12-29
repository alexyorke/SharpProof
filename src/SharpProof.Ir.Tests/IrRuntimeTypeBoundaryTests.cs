using System;
using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrRuntimeTypeBoundaryTests
{
    [Test]
    public void AShiftOfANarrowOperandIsNeitherFoldedNorEvaluated()
    {
        var factory = new IrFactory();
        var narrow = factory.GetOrCreateIntegerType(8, signed: false);
        var term = factory.Binary(IrBinaryOperator.ShiftLeft, factory.IntegerBits(narrow, 1), factory.IntegerBits(narrow, 1));

        Assert.That(term, Is.InstanceOf<IrBinaryTerm>());
        Assert.That(new IrInterpreter(factory).Evaluate(term).Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
    }

    [Test]
    public void RuntimeTypesRejectValueTypesAndUnregisteredOrContradictoryConversions()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "C");
        var operation = factory.CreateOperation("new C");

        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterRuntimeType(factory.IntegerType)));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterRuntimeConversion(type, factory.ObjectType, true)));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterAllocationRuntimeType(operation, type)));

        factory.RegisterRuntimeType(type);
        factory.RegisterRuntimeConversion(type, factory.ObjectType, true);

        Assert.DoesNotThrow((Action)(() => factory.RegisterRuntimeConversion(type, factory.ObjectType, true)));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterRuntimeConversion(type, factory.ObjectType, false)));
    }

    [Test]
    public void ATypeTestRejectsAValueTypeOperandOrTarget()
    {
        var factory = new IrFactory();
        var value = factory.CreateVariable("value", factory.ObjectType);

        Assert.Throws<ArgumentException>((Action)(() => factory.TypeTest(factory.Integer(1), factory.ObjectType, false)));
        Assert.Throws<ArgumentException>((Action)(() => factory.TypeTest(factory.Variable(value), factory.IntegerType, false)));
    }

    [Test]
    public void TheHeapFindsTheRuntimeTypeOfArraysAndEntryObjects()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "C");
        var arrayType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateSequenceValue(arrayType, ImmutableArray<IrValue>.Empty);
        var entry = factory.CreateReferenceValue(type, new IrObjectState { RuntimeType = type });
        var heap = new IrHeap();

        Assert.That(heap.TryGetRuntimeType(array, out _), Is.False);
        heap.RecordRuntimeType(array, arrayType);

        Assert.That(heap.TryGetRuntimeType(array, out var found), Is.True);
        Assert.That(found, Is.EqualTo(arrayType));
        Assert.That(heap.TryGetRuntimeType(factory.CreateIntegerValue(1), out _), Is.False);
        Assert.That(heap.TryGetRuntimeType(entry, out var entryType), Is.True);
        Assert.That(entryType, Is.EqualTo(type));
    }
}
