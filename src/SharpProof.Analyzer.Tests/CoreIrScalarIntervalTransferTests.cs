using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Dataflow;
using SharpProof.Ir;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class CoreIrScalarIntervalTransferTests
{
    [TestCase(8, true, (long)sbyte.MinValue, (long)sbyte.MaxValue)]
    [TestCase(8, false, 0L, (long)byte.MaxValue)]
    [TestCase(16, true, (long)short.MinValue, (long)short.MaxValue)]
    [TestCase(16, false, 0L, (long)ushort.MaxValue)]
    [TestCase(32, true, (long)int.MinValue, (long)int.MaxValue)]
    [TestCase(32, false, 0L, (long)uint.MaxValue)]
    [TestCase(64, true, long.MinValue, long.MaxValue)]
    public void SingletonArithmeticMatchesTotalInterpreter(int width, bool isSigned, long minimum, long maximum)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, isSigned);
        var info = factory.GetTypeInfo(type);

        Assert.That(CoreIrScalarIntervalTransfer.TryTypeRange(info, out var range), Is.True);
        Assert.That(range, Is.EqualTo(IntervalValue.Range(minimum, maximum)));

        ImmutableArray<long> samples = isSigned ? [minimum, minimum + 1, -1, 0, 1, maximum - 1, maximum] : [0, 1, maximum - 1, maximum];
        ImmutableArray<IrBinaryOperator> operations =
        [
            IrBinaryOperator.Add,
            IrBinaryOperator.Subtract,
            IrBinaryOperator.Multiply,
            IrBinaryOperator.Divide,
            IrBinaryOperator.Remainder,
        ];
        var x = factory.CreateVariable("x", type);
        var y = factory.CreateVariable("y", type);
        var interpreter = new IrInterpreter(factory);
        var negated = factory.Unary(IrUnaryOperator.Negate, factory.Variable(x));
        foreach (var sample in samples)
        {
            var result = interpreter.Evaluate(
                negated,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(x, factory.CreateIntegerValue(type, sample))
            );
            Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
            Assert.That(
                CoreIrScalarIntervalTransfer.Negate(info, IntervalValue.Constant(sample)).SingletonValue,
                Is.EqualTo(result.Value!.Integer)
            );
        }
        foreach (var operation in operations)
        {
            var term = factory.Binary(operation, factory.Variable(x), factory.Variable(y));
            foreach (var left in samples)
            {
                foreach (var right in samples)
                {
                    var values = ImmutableDictionary<IrVarId, IrValue>
                        .Empty.Add(x, factory.CreateIntegerValue(type, left))
                        .Add(y, factory.CreateIntegerValue(type, right));
                    var actual = interpreter.Evaluate(term, values);
                    Assert.That(actual.Status, Is.EqualTo(IrEvaluationStatus.Value));
                    var abstractValue = CoreIrScalarIntervalTransfer.Binary(
                        operation,
                        info,
                        IntervalValue.Constant(left),
                        IntervalValue.Constant(right)
                    );
                    Assert.That(
                        abstractValue.SingletonValue,
                        Is.EqualTo(actual.Value!.Integer),
                        $"{width}/{isSigned}: {left} {operation} {right}"
                    );
                }
            }
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ByteRangesContainEveryConcreteArithmeticResult(bool isSigned)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, isSigned);
        var info = factory.GetTypeInfo(type);
        var x = factory.CreateVariable("x", type);
        var y = factory.CreateVariable("y", type);
        var interpreter = new IrInterpreter(factory);
        var minimum = isSigned ? -128 : 0;
        var maximum = isSigned ? 127 : 255;
        ImmutableArray<IntervalValue> intervals =
        [
            IntervalValue.Range(minimum, minimum + 4),
            IntervalValue.Range(maximum - 4, maximum),
            IntervalValue.Range(0, 5),
            IntervalValue.Range(minimum, maximum),
        ];
        ImmutableArray<IrBinaryOperator> operations =
        [
            IrBinaryOperator.Add,
            IrBinaryOperator.Subtract,
            IrBinaryOperator.Multiply,
            IrBinaryOperator.Divide,
            IrBinaryOperator.Remainder,
        ];
        var domainSize = maximum - minimum + 1;
        var operandValues = new IrValue[domainSize];
        for (var value = minimum; value <= maximum; value++)
        {
            operandValues[value - minimum] = factory.CreateIntegerValue(type, value);
        }

        foreach (var operation in operations)
        {
            var term = factory.Binary(operation, factory.Variable(x), factory.Variable(y));
            var concreteResults = new long[domainSize, domainSize];
            var baseValues = ImmutableDictionary<IrVarId, IrValue>.Empty;
            for (var first = minimum; first <= maximum; first++)
            {
                var withX = baseValues.SetItem(x, operandValues[first - minimum]);
                for (var second = minimum; second <= maximum; second++)
                {
                    var values = withX.SetItem(y, operandValues[second - minimum]);
                    var actual = interpreter.Evaluate(term, values);
                    if (actual.Status != IrEvaluationStatus.Value)
                    {
                        Assert.Fail($"{isSigned}: {first} {operation} {second} returned {actual.Status}");
                    }
                    concreteResults[first - minimum, second - minimum] = actual.Value!.Integer;
                }
            }

            foreach (var left in intervals)
            {
                var firstStart = (int)(left.LowerBound ?? minimum);
                var firstEnd = (int)(left.UpperBound ?? maximum);
                foreach (var right in intervals)
                {
                    var secondStart = (int)(right.LowerBound ?? minimum);
                    var secondEnd = (int)(right.UpperBound ?? maximum);
                    var abstractValue = CoreIrScalarIntervalTransfer.Binary(operation, info, left, right);
                    for (var first = firstStart; first <= firstEnd; first++)
                    {
                        for (var second = secondStart; second <= secondEnd; second++)
                        {
                            var result = concreteResults[first - minimum, second - minimum];
                            if (!abstractValue.Contains(result))
                            {
                                Assert.Fail($"{isSigned}: {first} {operation} {second} = {result} outside {abstractValue}");
                            }
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void TightBoundsAndWrappingRemainDistinct()
    {
        var factory = new IrFactory();
        var type = factory.GetTypeInfo(factory.IntegerType);

        Assert.That(
            CoreIrScalarIntervalTransfer.Binary(IrBinaryOperator.Add, type, IntervalValue.Range(0, 10), IntervalValue.Range(2, 3)),
            Is.EqualTo(IntervalValue.Range(2, 13))
        );
        Assert.That(
            CoreIrScalarIntervalTransfer.Binary(IrBinaryOperator.Multiply, type, IntervalValue.Range(-3, -1), IntervalValue.Range(2, 4)),
            Is.EqualTo(IntervalValue.Range(-12, -2))
        );
        CoreIrScalarIntervalTransfer.TryTypeRange(type, out var full);

        Assert.That(
            CoreIrScalarIntervalTransfer.Binary(
                IrBinaryOperator.Add,
                type,
                IntervalValue.Range(int.MaxValue - 1, int.MaxValue),
                IntervalValue.Constant(1)
            ),
            Is.EqualTo(full)
        );
        Assert.That(CoreIrScalarIntervalTransfer.Binary(IrBinaryOperator.Add, type, IntervalValue.Bottom, full).IsBottom, Is.True);
    }

    [TestCase(8, true, 32, false, -1L, (long)uint.MaxValue)]
    [TestCase(32, false, 64, true, (long)uint.MaxValue, (long)uint.MaxValue)]
    [TestCase(32, true, 8, false, 256L, 0L)]
    [TestCase(32, false, 32, true, (long)uint.MaxValue, -1L)]
    [TestCase(64, true, 32, true, long.MinValue, 0L)]
    [TestCase(16, true, 8, true, 128L, (long)sbyte.MinValue)]
    [TestCase(8, false, 16, true, (long)byte.MaxValue, (long)byte.MaxValue)]
    [TestCase(32, true, 64, true, (long)int.MinValue, (long)int.MinValue)]
    public void CastsMatchTheInterpreterAndClrBoundaryValues(
        int sourceWidth,
        bool sourceIsSigned,
        int targetWidth,
        bool targetIsSigned,
        long input,
        long expected
    )
    {
        var factory = new IrFactory();
        var source = factory.GetOrCreateIntegerType(sourceWidth, sourceIsSigned);
        var target = factory.GetOrCreateIntegerType(targetWidth, targetIsSigned);
        var variable = factory.CreateVariable("value", source);
        var concrete = new IrInterpreter(factory).Evaluate(
            factory.Cast(target, factory.Variable(variable)),
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(variable, factory.CreateIntegerValue(source, input))
        );

        Assert.That(concrete.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(concrete.Value!.Integer, Is.EqualTo(expected));
        Assert.That(
            CoreIrScalarIntervalTransfer
                .Cast(factory.GetTypeInfo(source), factory.GetTypeInfo(target), IntervalValue.Constant(input))
                .SingletonValue,
            Is.EqualTo(expected)
        );
    }

    [Test]
    public void SparseCarrierExtremaRemainContained()
    {
        var factory = new IrFactory();
        var type = factory.GetTypeInfo(factory.GetOrCreateIntegerType(64, true));
        var even = IntervalValue.Congruent(null, null, 2, 0);
        var odd = IntervalValue.Congruent(null, null, 2, 1);
        foreach (
            var (interval, first, last) in ImmutableArray.Create(
                (even, long.MinValue, long.MaxValue - 1),
                (odd, long.MinValue + 1, long.MaxValue)
            )
        )
        {
            var sum = CoreIrScalarIntervalTransfer.Binary(IrBinaryOperator.Add, type, interval, IntervalValue.Constant(0));
            Assert.That(sum.Contains(first) && sum.Contains(last), Is.True);
            Assert.That(CoreIrScalarIntervalTransfer.Cast(type, type, interval), Is.EqualTo(interval));
            var negated = CoreIrScalarIntervalTransfer.Negate(type, interval);
            Assert.That(negated.Contains(unchecked(-first)) && negated.Contains(unchecked(-last)), Is.True);
        }
    }

    [Test]
    public void CastsPreserveSafeCongruenceAndCompleteWrapping()
    {
        var factory = new IrFactory();
        var source = factory.GetTypeInfo(factory.IntegerType);
        var wide = factory.GetTypeInfo(factory.GetOrCreateIntegerType(64, true));
        var unsigned = factory.GetTypeInfo(factory.GetOrCreateIntegerType(32, false));
        var octet = factory.GetTypeInfo(factory.GetOrCreateIntegerType(8, false));
        var sparse = IntervalValue.Congruent(0, 10, 2, 0);

        Assert.That(CoreIrScalarIntervalTransfer.Cast(source, wide, sparse), Is.EqualTo(sparse));
        Assert.That(CoreIrScalarIntervalTransfer.Cast(source, octet, IntervalValue.Constant(256)), Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(
            CoreIrScalarIntervalTransfer.Cast(source, unsigned, IntervalValue.Constant(-1)),
            Is.EqualTo(IntervalValue.Constant(uint.MaxValue))
        );
        Assert.That(
            CoreIrScalarIntervalTransfer.Negate(wide, IntervalValue.Constant(long.MinValue)),
            Is.EqualTo(IntervalValue.Constant(long.MinValue))
        );
        Assert.That(CoreIrScalarIntervalTransfer.Negate(wide, IntervalValue.Range(long.MinValue, 0)), Is.EqualTo(IntervalValue.Top));
        Assert.That(
            CoreIrScalarIntervalTransfer.TryTypeRange(factory.GetTypeInfo(factory.GetOrCreateIntegerType(64, false)), out _),
            Is.False
        );
    }
}
