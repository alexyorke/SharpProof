using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrTraversalTests
{
    [Test]
    public void ChildrenCoverEveryTermKindInSemanticOrder()
    {
        var factory = new IrFactory();
        var totalFactory = new IrFactory();
        var boolean = factory.CreateVariable("boolean", factory.BooleanType);
        var integer = factory.CreateVariable("integer", factory.IntegerType);
        var receiverType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Receiver");
        var receiver = factory.CreateVariable("receiver", receiverType);
        var sequenceType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var sequence = factory.CreateVariable("sequence", sequenceType);
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            receiverType,
            "Read",
            factory.IntegerType,
            isStatic: false,
            factory.IntegerType);
        var booleanTerm = factory.Variable(boolean);
        var integerTerm = factory.Variable(integer);
        var receiverTerm = factory.Variable(receiver);
        var sequenceTerm = factory.Variable(sequence);
        var opaque = factory.PureOpaque(
            member,
            receiverTerm,
            integerTerm);
        var shapes =
            ImmutableArray.Create<(IrTermKind Kind, IrTerm Term, ImmutableArray<IrTerm> Children)>(
                (IrTermKind.Boolean, factory.Boolean(true), []),
                (IrTermKind.Integer, factory.Integer(1), []),
                (IrTermKind.String, factory.String("text"), []),
                (IrTermKind.Null, factory.Null(receiverType), []),
                (IrTermKind.EmptyArray, totalFactory.EmptyArray(totalFactory.GetOrCreateSequenceType(totalFactory.IntegerType)), []),
                (IrTermKind.Variable, integerTerm, []),
                (IrTermKind.Opaque, opaque, [receiverTerm, integerTerm]),
                (IrTermKind.Unary,
                    factory.Unary(IrUnaryOperator.Not, booleanTerm),
                    [booleanTerm]),
                (IrTermKind.Binary,
                    factory.Binary(
                        IrBinaryOperator.Add,
                        integerTerm,
                        factory.Integer(1)),
                    [integerTerm, factory.Integer(1)]),
                (IrTermKind.Conditional,
                    factory.Conditional(
                        booleanTerm,
                        integerTerm,
                        factory.Integer(2)),
                    [booleanTerm, integerTerm, factory.Integer(2)]),
                (IrTermKind.Cast,
                    factory.Cast(factory.ObjectType, receiverTerm),
                    [receiverTerm]),
                (IrTermKind.Length,
                    factory.Length(sequenceTerm),
                    [sequenceTerm]),
                (IrTermKind.SequenceAccess,
                    factory.SequenceAccess(sequenceTerm, integerTerm),
                    [sequenceTerm, integerTerm]),
                (IrTermKind.TypeTest,
                    factory.TypeTest(receiverTerm, receiverType, exact: true),
                    [receiverTerm])
            );

        Assert.That(
            shapes.Select(static shape => shape.Kind),
            Is.EquivalentTo(Enum.GetValues<IrTermKind>()));
        foreach (var shape in shapes)
        {
            Assert.That(shape.Term.Kind, Is.EqualTo(shape.Kind));
            Assert.That(
                IrTraversal.GetChildren(shape.Term),
                Is.EqualTo(shape.Children),
                shape.Kind.ToString());

            var pending = IrTraversal.PushChildren(shape.Term, ImmutableStack<IrTerm>.Empty);
            var pushed = ImmutableArray.CreateBuilder<IrTerm>();
            while (!pending.IsEmpty)
            {
                pushed.Add(pending.Peek());
                pending = pending.Pop();
            }
            Assert.That(
                pushed.ToImmutable(),
                Is.EqualTo(shape.Children.Reverse()),
                shape.Kind + " push order");

            var mutablePending = new Stack<IrTerm>();
            IrTraversal.PushChildren(shape.Term, mutablePending);
            var mutablePushed = ImmutableArray.CreateBuilder<IrTerm>();
            while (mutablePending.Count != 0)
            {
                mutablePushed.Add(mutablePending.Pop());
            }
            Assert.That(
                mutablePushed.ToImmutable(),
                Is.EqualTo(shape.Children.Reverse()),
                shape.Kind + " mutable push order");
        }
    }

    [Test]
    public void VariableCollectionDeduplicatesSharedTermsAcrossRoots()
    {
        var factory = new IrFactory();
        var condition = factory.CreateVariable("condition", factory.BooleanType);
        var first = factory.CreateVariable("first", factory.IntegerType);
        var second = factory.CreateVariable("second", factory.IntegerType);
        var shared = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(first),
            factory.Variable(second));
        var root = factory.Conditional(
            factory.Variable(condition),
            shared,
            shared);

        var variables = IrTraversal.CollectVariables(
            [root, shared, factory.Variable(first)]);

        Assert.That(
            variables,
            Is.EquivalentTo(ImmutableArray.Create(condition, first, second)));

        Assert.That(
            IrTraversal.CollectVariables(root),
            Is.EquivalentTo(ImmutableArray.Create(condition, first, second)));

        Assert.That(
            IrTraversal.CollectVariables(factory.Variable(first)),
            Is.EquivalentTo(ImmutableArray.Create(first)));

        Assert.That(
            IrTraversal.CollectVariables(factory.Integer(1)),
            Is.Empty);
    }
}
