using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrDefaultObjectReplayTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void FreshDefaultsRecoverAfterPriorInvalidationAndExpireAfterAnotherWriter(bool boolean, bool invalidateAgain)
    {
        var factory = new IrFactory();
        var type = boolean ? factory.BooleanType : factory.IntegerType;
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", type, false);
        var value = factory.CreateReferenceValue(factory.ObjectType, new object());
        var heap = new IrHeap();
        heap.Invalidate();
        heap.RegisterFreshObject(value);
        if (invalidateAgain)
        {
            heap.Invalidate();
        }
        var result = new IrInterpreter(factory).Evaluate(
            factory.PureOpaque(field, factory.Variable(owner)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(owner, value),
            null,
            heap,
            default
        );

        Assert.That(result.Status, Is.EqualTo(invalidateAgain ? IrEvaluationStatus.Unsupported : IrEvaluationStatus.Value));
        Assert.That(heap.ConsumedApproximation, Is.EqualTo(invalidateAgain));
        if (!invalidateAgain)
        {
            if (boolean)
            {
                Assert.That(result.Value!.Boolean, Is.False);
            }
            else
            {
                Assert.That(result.Value!.Integer, Is.Zero);
            }
        }
    }

    [TestCase(false, "object")]
    [TestCase(true, "object")]
    [TestCase(false, "string")]
    [TestCase(true, "string")]
    [TestCase(false, "sequence")]
    [TestCase(true, "sequence")]
    public void FreshNullableFieldsDefaultToNullAndExpireAfterInvalidation(bool invalidateAgain, string fieldKind)
    {
        var factory = new IrFactory();
        var fieldType = fieldKind switch
        {
            "string" => factory.StringType,
            "sequence" => factory.GetOrCreateSequenceType(factory.IntegerType),
            _ => factory.ObjectType
        };
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", fieldType, false);
        var value = factory.CreateReferenceValue(factory.ObjectType, new object());
        var heap = new IrHeap();
        heap.Invalidate();
        heap.RegisterFreshObject(value);
        if (invalidateAgain)
        {
            heap.Invalidate();
        }
        var result = new IrInterpreter(factory).Evaluate(
            factory.PureOpaque(field, factory.Variable(owner)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(owner, value),
            null,
            heap,
            default
        );

        Assert.That(result.Status, Is.EqualTo(invalidateAgain ? IrEvaluationStatus.Unsupported : IrEvaluationStatus.Value));
        Assert.That(heap.ConsumedApproximation, Is.EqualTo(invalidateAgain));
        if (!invalidateAgain)
        {
            Assert.That(result.Value!.Kind, Is.EqualTo(IrValueKind.Null));
            Assert.That(result.Value.Type, Is.EqualTo(fieldType));
        }
    }

    [Test]
    public void StoredReferenceFieldOnFreshObjectOverridesDefaultNull()
    {
        var factory = new IrFactory();
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", factory.ObjectType, false);
        var holder = factory.CreateReferenceValue(factory.ObjectType, new object());
        var stored = factory.CreateReferenceValue(factory.ObjectType, new object());
        var heap = new IrHeap();
        heap.RegisterFreshObject(holder);
        heap.Fields[(holder.Reference, field)] = stored;

        var result = new IrInterpreter(factory).Evaluate(
            factory.PureOpaque(field, factory.Variable(owner)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(owner, holder),
            null,
            heap,
            default
        );

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value, Is.SameAs(stored));
        Assert.That(heap.ConsumedApproximation, Is.False);
    }

    [Test]
    public void NonFreshReferenceFieldDoesNotDefaultToNull()
    {
        var factory = new IrFactory();
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "field:Value", factory.ObjectType, false);
        var holder = factory.CreateReferenceValue(factory.ObjectType, new object());
        var heap = new IrHeap();

        var result = new IrInterpreter(factory).Evaluate(
            factory.PureOpaque(field, factory.Variable(owner)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(owner, holder),
            null,
            heap,
            default
        );

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
    }
}
