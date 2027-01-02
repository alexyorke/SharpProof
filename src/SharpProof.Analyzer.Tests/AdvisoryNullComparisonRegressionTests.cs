using System.Collections.Immutable;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Dataflow;
using SharpProof.Ir;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryNullComparisonRegressionTests
{
    private const string TrueViolation = "Call to 'NeedTrue' violates precondition 'flag'";
    private const string NonNullViolation = "Call to 'NeedNonNull' violates precondition 'null != value'";

    [TestCase("string? s = null; return NeedTrue(null != s);", TrueViolation)]
    [TestCase("string? s = \"ok\"; return NeedTrue(null != s);", null)]
    [TestCase("string? s = null; return NeedTrue(null == s);", null)]
    [TestCase("string? s = \"ok\"; return NeedTrue(null == s);", TrueViolation)]
    [TestCase("string? s = null; return NeedTrue(s != null);", TrueViolation)]
    [TestCase("string? s = \"ok\"; return NeedTrue(s != null);", null)]
    [TestCase("string? s = null; bool ok = null != s; return NeedTrue(ok);", TrueViolation)]
    [TestCase("string? s = \"ok\"; bool ok = null != s; return NeedTrue(ok);", null)]
    [TestCase("return NeedTrue(null != input);", null)]
    [TestCase("return NeedTrue(null == input);", null)]
    public async Task SymmetricNullComparisonsReportViolationsAndStayQuietWhenValidOrUnknown(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static bool NeedTrue(bool flag) { Contract.Requires(flag); return flag; } "
                + "public static bool Caller(string? input) { "
                + body
                + " } }",
            "contracts",
            ["SP0027"]
        );

        Assert.That(
            diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)),
            expected == null ? Is.Empty : Is.EqualTo([expected])
        );
    }

    [TestCase("return NeedNonNull(null);", NonNullViolation)]
    [TestCase("return NeedNonNull(\"ok\");", null)]
    [TestCase("return NeedNonNull(input);", null)]
    [TestCase("if (null == input) return NeedNonNull(input); return \"\";", NonNullViolation)]
    [TestCase("if (input == null) return NeedNonNull(input); return \"\";", NonNullViolation)]
    [TestCase("if (input is null) return NeedNonNull(input); return \"\";", NonNullViolation)]
    [TestCase("if (null != input) return NeedNonNull(input); return \"\";", null)]
    [TestCase("if (input != null) return NeedNonNull(input); return \"\";", null)]
    [TestCase("string? saved = input; if (saved == null) return NeedNonNull(input); return \"\";", NonNullViolation)]
    [TestCase("string? saved = input; input = \"ok\"; if (saved == null) return NeedNonNull(input); return \"\";", null)]
    public async Task YodaStyleNullPreconditionHandlesNullNonNullAndMaybeNull(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static string NeedNonNull(string? value) { Contract.Requires(null != value); return value!; } "
                + "public static string Caller(string? input) { "
                + body
                + " } }",
            "contracts",
            ["SP0027"]
        );

        Assert.That(
            diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)),
            expected == null ? Is.Empty : Is.EqualTo([expected])
        );
    }

    [TestCase("if (null == input) return NeedNonNullObject(input); return null;")]
    [TestCase("if (input == null) return NeedNonNullObject(input); return null;")]
    public async Task YodaStyleObjectNullPreconditionReportsViolation(string body)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static object NeedNonNullObject(object? value) { Contract.Requires(null != value); return value!; } "
                + "public static object? Caller(object? input) { "
                + body
                + " } }",
            "contracts",
            ["SP0027"]
        );

        Assert.That(
            diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)),
            Is.EqualTo(["Call to 'NeedNonNullObject' violates precondition 'null != value'"])
        );
    }

    [Test]
    public void EvalHandlesLeftAndRightNullComparisonsWithoutAddingGaps()
    {
        var factory = new IrFactory();
        var refType = factory.StringType;
        var value = factory.CreateVariable("value", refType);
        var leftEq = factory.CreateVariable("leftEq", factory.BooleanType);
        var leftNeq = factory.CreateVariable("leftNeq", factory.BooleanType);
        var rightEq = factory.CreateVariable("rightEq", factory.BooleanType);
        var rightNeq = factory.CreateVariable("rightNeq", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), leftEq, factory.Binary(IrBinaryOperator.Equal, factory.Null(refType), factory.Variable(value)));
        builder.Assign(entry, factory.CreateOperation(), leftNeq, factory.Binary(IrBinaryOperator.NotEqual, factory.Null(refType), factory.Variable(value)));
        builder.Assign(entry, factory.CreateOperation(), rightEq, factory.Binary(IrBinaryOperator.Equal, factory.Variable(value), factory.Null(refType)));
        builder.Assign(entry, factory.CreateOperation(), rightNeq, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(value), factory.Null(refType)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(leftEq));
        var program = builder.Build();

        var maybeNull = new CoreIrAdvisoryInterpreter(program, [value, leftEq, leftNeq, rightEq, rightNeq]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty
        );
        Assert.That(maybeNull.Accepted, Is.True);
        Assert.That(maybeNull.Gaps, Is.Empty);
        var m = maybeNull.RequireOutput(0);
        Assert.That(m.Values[leftEq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(m.Values[leftNeq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(m.Values[rightEq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(m.Values[rightNeq], Is.EqualTo(IntervalValue.Range(0, 1)));

        var factory2 = new IrFactory();
        var value2 = factory2.CreateVariable("value", factory2.StringType);
        var eqNull = factory2.CreateVariable("eqNull", factory2.BooleanType);
        var neqNull = factory2.CreateVariable("neqNull", factory2.BooleanType);
        var eqNonNull = factory2.CreateVariable("eqNonNull", factory2.BooleanType);
        var neqNonNull = factory2.CreateVariable("neqNonNull", factory2.BooleanType);
        var builder2 = new IrProgramBuilder(factory2);
        var entry2 = builder2.CreateBlock();
        builder2.Assign(entry2, factory2.CreateOperation(), value2, factory2.Null(factory2.StringType));
        builder2.Assign(entry2, factory2.CreateOperation(), eqNull, factory2.Binary(IrBinaryOperator.Equal, factory2.Null(factory2.StringType), factory2.Variable(value2)));
        builder2.Assign(entry2, factory2.CreateOperation(), neqNull, factory2.Binary(IrBinaryOperator.NotEqual, factory2.Null(factory2.StringType), factory2.Variable(value2)));
        builder2.Assign(entry2, factory2.CreateOperation(), value2, factory2.String("ok"));
        builder2.Assign(entry2, factory2.CreateOperation(), eqNonNull, factory2.Binary(IrBinaryOperator.Equal, factory2.Null(factory2.StringType), factory2.Variable(value2)));
        builder2.Assign(entry2, factory2.CreateOperation(), neqNonNull, factory2.Binary(IrBinaryOperator.NotEqual, factory2.Null(factory2.StringType), factory2.Variable(value2)));
        builder2.Return(entry2, factory2.CreateOperation(), factory2.Variable(eqNonNull));
        var program2 = builder2.Build();

        var known = new CoreIrAdvisoryInterpreter(program2, [value2, eqNull, neqNull, eqNonNull, neqNonNull]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty
        );
        Assert.That(known.Accepted, Is.True);
        Assert.That(known.Gaps, Is.Empty);
        var k = known.RequireOutput(0);
        Assert.That(k.Values[eqNull], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(k.Values[neqNull], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(k.Values[eqNonNull], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(k.Values[neqNonNull], Is.EqualTo(IntervalValue.Constant(1)));
    }
}
