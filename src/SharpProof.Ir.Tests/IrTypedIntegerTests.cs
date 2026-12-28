using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
internal sealed class IrTypedIntegerTests
{
    [Test]
    public void TypedInterningIncludesWidthAndSign()
    {
        var factory = new IrFactory();
        var types = ImmutableHashSet.CreateBuilder<IrTypeId>();
        foreach (var width in ImmutableArray.Create(8, 16, 32, 64))
        {
            foreach (var isSigned in ImmutableArray.Create(false, true))
            {
                var type = factory.GetOrCreateIntegerType(width, isSigned);
                Assert.That(factory.GetOrCreateIntegerType(width, isSigned), Is.EqualTo(type));
                Assert.That((factory.GetTypeInfo(type).Width, factory.GetTypeInfo(type).Signed), Is.EqualTo((width, isSigned)));
                Assert.That(types.Add(type), Is.True);
            }
        }

        Assert.That(factory.IntegerType, Is.EqualTo(factory.GetOrCreateIntegerType(32, true)));
    }

    [Test]
    public void FullUnsignedBitsAreStoredPrintedAndInternedWithoutSignedTruncation()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var term = factory.Integer(type, ulong.MaxValue);
        var value = factory.CreateIntegerValue(type, ulong.MaxValue);

        Assert.That(term.Bits, Is.EqualTo(ulong.MaxValue));
        Assert.That(value.IntegerBits, Is.EqualTo(ulong.MaxValue));
        Assert.That(factory.IntegerBits(type, ulong.MaxValue), Is.SameAs(term));
        Assert.That(new IrPrinter(factory).Print(term), Is.EqualTo("18446744073709551615"));
        Assert.Throws<OverflowException>(
            (Action)(
                () =>
                {
                    _ = value.Integer;
                }
            )
        );
        Assert.Throws<OverflowException>(
            (Action)(
                () =>
                {
                    _ = term.Value;
                }
            )
        );
    }

    [Test]
    public void InvalidWidthsRangesAndMixedArithmeticAreRejected()
    {
        var factory = new IrFactory();
        var signed = factory.GetOrCreateIntegerType(8, true);
        var unsigned = factory.GetOrCreateIntegerType(8, false);

        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => factory.GetOrCreateIntegerType(7, true)));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => factory.Integer(signed, 128L)));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => factory.CreateIntegerValue(unsigned, -1L)));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => factory.IntegerBits(unsigned, 256)));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Binary(IrBinaryOperator.Add, factory.IntegerBits(signed, 1), factory.IntegerBits(unsigned, 1)))
        );
    }

    [TestCase(64, false, ulong.MaxValue, false)]
    [TestCase(64, false, 1UL << 63, false)]
    [TestCase(64, false, 256UL, false)]
    [TestCase(64, false, 255UL, true)]
    [TestCase(8, true, 255UL, false)]
    [TestCase(8, false, 255UL, true)]
    public void ElementStoreChecksFullIndexBeforeRecordingAWrite(int width, bool isSigned, ulong bits, bool inBounds)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        var index = factory.IntegerBits(factory.GetOrCreateIntegerType(width, isSigned), bits);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var store = builder.ElementStore(block, factory.CreateOperation(), factory.Variable(array), index, factory.Integer(7));
        builder.Return(block, factory.CreateOperation(), factory.SequenceAccess(factory.Variable(array), factory.Integer(255)));
        var values = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            array,
            factory.CreateSequenceValue(type, Enumerable.Repeat(factory.CreateIntegerValue(0), 256))
        );
        var writes = 0;
        var result = new IrProgramInterpreter(factory).Execute(
            builder.Build(),
            values,
            64,
            new IrProgramReplayOptions(_ => null) { WriteObserver = _ => writes++ }
        );

        if (inBounds)
        {
            Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(result.ReturnValue!.Integer, Is.EqualTo(7));
            Assert.That(writes, Is.EqualTo(1));
            return;
        }

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
        Assert.That(result.Instruction, Is.SameAs(store));
        Assert.That(result.Unsupported!.Detail, Does.Contain("element store was not in bounds"));
        Assert.That(writes, Is.Zero);
    }

    [Test]
    public void SequenceElementsKeepTheirIntegerWidthAndSignedness()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(16, false);
        var sequenceType = factory.GetOrCreateSequenceType(type);
        var variable = factory.CreateVariable("sequence", sequenceType);
        var result = new IrInterpreter(factory).Evaluate(
            factory.SequenceAccess(factory.Variable(variable), factory.Integer(0)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                variable,
                factory.CreateSequenceValue(sequenceType, [factory.CreateIntegerValue(type, ushort.MaxValue)])
            )
        );

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Type, Is.EqualTo(type));
        Assert.That(result.Value.IntegerBits, Is.EqualTo(ushort.MaxValue));
    }

    public static IEnumerable<object[]> BoxedIntegers()
    {
        yield return [8, true, (object)sbyte.MinValue, 128UL];
        yield return [8, false, (object)byte.MaxValue, 255UL];
        yield return [16, true, (object)short.MinValue, 32768UL];
        yield return [16, false, (object)ushort.MaxValue, 65535UL];
        yield return [32, true, (object)int.MinValue, 2147483648UL];
        yield return [32, true, (object)System.DayOfWeek.Friday, 5UL];
        yield return [32, true, (object)(System.DayOfWeek)(-1), 4294967295UL];
        yield return [32, false, (object)uint.MaxValue, 4294967295UL];
        yield return [64, true, (object)long.MinValue, 9223372036854775808UL];
        yield return [64, false, (object)ulong.MaxValue, ulong.MaxValue];
    }

    [TestCaseSource(nameof(BoxedIntegers))]
    public void UnboxingRetainsExactClrWidthSignAndHighBits(int width, bool isSigned, object boxed, ulong expected)
    {
        System.ArgumentNullException.ThrowIfNull(boxed);

        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, isSigned);
        var variable = factory.CreateVariable("boxed", factory.ObjectType);
        var values = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
            variable,
            factory.CreateReferenceValue(factory.ObjectType, boxed)
        );
        var result = new IrInterpreter(factory).Evaluate(factory.Cast(type, factory.Variable(variable)), values);

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Type, Is.EqualTo(type));
        Assert.That(result.Value.IntegerBits, Is.EqualTo(expected));
        Assert.That(result.Value.IntegerNumericValue, Is.EqualTo(new BigInteger(Convert.ToDecimal(boxed, CultureInfo.InvariantCulture))));
    }

    [TestCase(IrBinaryOperator.LessThanOrEqual, true, true)]
    [TestCase(IrBinaryOperator.LessThanOrEqual, false, false)]
    [TestCase(IrBinaryOperator.GreaterThan, true, false)]
    [TestCase(IrBinaryOperator.GreaterThan, false, true)]
    public void ComparisonInterpretsTheSignBitBeforeFolding(IrBinaryOperator operation, bool isSigned, bool expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, isSigned);
        var left = factory.CreateVariable("left", type);
        var right = factory.CreateVariable("right", type);
        var values = global::System
            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(left, factory.CreateIntegerValueFromBits(type, 128))
            .SetItem(right, factory.CreateIntegerValueFromBits(type, 127));
        var runtime = new IrInterpreter(factory).Evaluate(
            factory.Binary(operation, factory.Variable(left), factory.Variable(right)),
            values
        );
        var folded = (IrBooleanTerm)factory.Binary(operation, factory.IntegerBits(type, 128), factory.IntegerBits(type, 127));

        Assert.That(runtime.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(runtime.Value!.Boolean, Is.EqualTo(expected));
        Assert.That(folded.Value, Is.EqualTo(expected));
    }

    [TestCase(1UL, 255UL)]
    [TestCase(128UL, 128UL)]
    public void TypedNegationWrapsAndFoldsTheSameBits(ulong bits, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, true);
        var variable = factory.CreateVariable("value", type);
        var result = new IrInterpreter(factory).Evaluate(
            factory.Unary(IrUnaryOperator.Negate, factory.Variable(variable)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                variable,
                factory.CreateIntegerValueFromBits(type, bits)
            )
        );
        var folded = (IrIntegerTerm)factory.Unary(IrUnaryOperator.Negate, factory.IntegerBits(type, bits));

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Type, Is.EqualTo(type));
        Assert.That(result.Value.IntegerBits, Is.EqualTo(expected));
        Assert.That(folded.Bits, Is.EqualTo(expected));
    }

    [Test]
    public void IntegerStorageRejectsBooleanTypesAndNonintegerOperations()
    {
        var factory = new IrFactory();

        var exception = Assert.Throws<ArgumentException>((Action)(() => factory.CreateIntegerValueFromBits(factory.BooleanType, 0)));
        Assert.That(exception!.ParamName, Is.EqualTo("type"));

        var integer = IrInteger.FromBits(factory.GetTypeInfo(factory.IntegerType), 1);

        Assert.That(
            IrBitVectorOperations.Evaluate(IrBinaryOperator.StringConcat, integer, integer).Kind,
            Is.EqualTo(IrScalarResultKind.Unsupported)
        );
    }
}
