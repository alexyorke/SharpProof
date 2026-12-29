using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
internal sealed class IrScalarCoverageTests
{
    [TestCase(IrBinaryOperator.Add, 6, 4, IrScalarResultKind.Integer, 10)]
    [TestCase(IrBinaryOperator.Subtract, 6, 4, IrScalarResultKind.Integer, 2)]
    [TestCase(IrBinaryOperator.Multiply, 6, 4, IrScalarResultKind.Integer, 24)]
    [TestCase(IrBinaryOperator.Divide, 7, 2, IrScalarResultKind.Integer, 3)]
    [TestCase(IrBinaryOperator.Remainder, 7, 2, IrScalarResultKind.Integer, 1)]
    [TestCase(IrBinaryOperator.BitwiseAnd, 6, 3, IrScalarResultKind.Integer, 2)]
    [TestCase(IrBinaryOperator.BitwiseOr, 6, 3, IrScalarResultKind.Integer, 7)]
    [TestCase(IrBinaryOperator.BitwiseXor, 6, 3, IrScalarResultKind.Integer, 5)]
    [TestCase(IrBinaryOperator.LessThan, 6, 3, IrScalarResultKind.Boolean, 0)]
    [TestCase(IrBinaryOperator.LessThan, 3, 6, IrScalarResultKind.Boolean, 1)]
    [TestCase(IrBinaryOperator.LessThanOrEqual, 6, 6, IrScalarResultKind.Boolean, 1)]
    [TestCase(IrBinaryOperator.GreaterThan, 6, 3, IrScalarResultKind.Boolean, 1)]
    [TestCase(IrBinaryOperator.GreaterThanOrEqual, 3, 6, IrScalarResultKind.Boolean, 0)]
    [TestCase(IrBinaryOperator.Divide, 7, 0, IrScalarResultKind.DivideByZero, 0)]
    [TestCase(IrBinaryOperator.Remainder, 7, 0, IrScalarResultKind.DivideByZero, 0)]
    [TestCase(IrBinaryOperator.Add, long.MaxValue, 1, IrScalarResultKind.Overflow, 0)]
    [TestCase(IrBinaryOperator.Subtract, long.MinValue, 1, IrScalarResultKind.Overflow, 0)]
    [TestCase(IrBinaryOperator.Multiply, long.MaxValue, 2, IrScalarResultKind.Overflow, 0)]
    [TestCase(IrBinaryOperator.Divide, long.MinValue, -1, IrScalarResultKind.Overflow, 0)]
    [TestCase(IrBinaryOperator.Equal, 1, 1, IrScalarResultKind.Unsupported, 0)]
    public void MathematicalIntegersEvaluateWithCheckedArithmetic(
        IrBinaryOperator @operator,
        long left,
        long right,
        IrScalarResultKind kind,
        long value
    )
    {
        var result = IrScalarOperations.Evaluate(@operator, left, right);

        Assert.That(result.Kind, Is.EqualTo(kind));
        Assert.That(result.Value, Is.EqualTo(value));
    }

    [Test]
    public void ATypeTestOfAnUnavailableValueKeepsTheFailure()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Widget");
        var missing = factory.CreateVariable("missing", type);
        var result = new IrInterpreter(factory).Evaluate(
            factory.TypeTest(factory.Variable(missing), type, exact: false),
            ImmutableDictionary<IrVarId, IrValue>.Empty
        );

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
        Assert.That(result.Unsupported!.Reason, Is.EqualTo(IrUnsupportedReason.MissingVariable));
    }

    [Test]
    public void ACastOfAReferenceToAnArrayHasNoRuntimeTypeRelation()
    {
        var factory = new IrFactory();
        var interpreter = new IrInterpreter(factory);
        var operand = IrEvaluationResult.FromValue(factory.CreateReferenceValue(factory.ObjectType, new object()));
        var cast = interpreter.EvaluateCastValue(factory.GetOrCreateSequenceType(factory.IntegerType), operand);

        Assert.That(cast.Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
        Assert.That(cast.Unsupported!.Reason, Is.EqualTo(IrUnsupportedReason.UnsupportedCast));
    }

    [Test]
    public void SubstitutingIntoASequenceAccessRebuildsOnlyAChangedAccess()
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", sequenceType);
        var index = factory.CreateVariable("index", factory.IntegerType);
        var access = factory.SequenceAccess(factory.Variable(array), factory.Variable(index));
        var other = factory.CreateVariable("other", factory.IntegerType);

        Assert.That(IrSubstitution.Substitute(factory, access, other, factory.Integer(3)), Is.SameAs(access));

        var rebuilt = IrSubstitution.Substitute(factory, access, index, factory.Integer(3));

        Assert.That(rebuilt, Is.Not.SameAs(access));
        Assert.That(rebuilt, Is.EqualTo(factory.SequenceAccess(factory.Variable(array), factory.Integer(3))));

        var replacement = factory.CreateVariable("replacement", sequenceType);

        Assert.That(
            IrSubstitution.Substitute(factory, access, array, factory.Variable(replacement)),
            Is.EqualTo(factory.SequenceAccess(factory.Variable(replacement), factory.Variable(index)))
        );
    }
}
