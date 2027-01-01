using System.Collections.Immutable;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Dataflow;
using SharpProof.Ir;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryIntervalComparisonGeneralizationTests
{
    private const string PositiveViolation = "Call to 'Need' violates precondition 'value > 0'";
    private const string TrueViolation = "Call to 'NeedTrue' violates precondition 'flag'";
    private const string AtLeastFiveViolation = "Call to 'NeedAtLeastFive' violates precondition 'value >= 5'";
    private const string BelowFiveViolation = "Call to 'NeedBelowFive' violates precondition 'value < 5'";

    [TestCase("if (low <= 0 && high >= 1) { if (low < high) return 0; return Need(0); } return 0;", null)]
    [TestCase("if (low <= 0 && high >= 0) { if (low < high) return 0; return Need(0); } return 0;", PositiveViolation)]
    [TestCase("if (low < 1) return Need(low > 0 ? 1 : 0); return 0;", PositiveViolation)]
    [TestCase("if (low < 2) return Need(low > 0 ? 1 : 0); return 0;", null)]
    [TestCase("if (low < 1 && high > 0) return Need(low >= high ? 1 : 0); return 0;", PositiveViolation)]
    [TestCase("if (low <= 0 && high >= 0) return Need(low >= high ? 1 : 0); return 0;", null)]
    public async Task IntervalComparisonsWorkInBranchesAndExpressions(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "public static int Caller(int low, int high) { "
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

    [TestCase("if (x <= 0) return NeedTrue(x > 0 && other); return true;", TrueViolation)]
    [TestCase("if (x <= 1) return NeedTrue(x > 0 && other); return true;", null)]
    [TestCase("if (x <= 0) { bool ok = x > 0; return NeedTrue(ok); } return true;", TrueViolation)]
    [TestCase("if (x <= 1) { bool ok = x > 0; return NeedTrue(ok); } return true;", null)]
    [TestCase("bool ok = x > 0; x = -1; if (x <= 0) return NeedTrue(ok); return true;", null)]
    public async Task BooleanIntervalComparisonsRespectLiveOrigins(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static bool NeedTrue(bool flag) { Contract.Requires(flag); return flag; } "
                + "public static bool Caller(int x, bool other) { "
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

    [TestCase("if (items != null && items.Length < 5) return NeedAtLeastFive(items.Length); return 0;", AtLeastFiveViolation)]
    [TestCase("if (items != null && items.Length <= 4) return NeedAtLeastFive(items.Length); return 0;", AtLeastFiveViolation)]
    [TestCase("if (items != null && items.Length >= 5) return NeedAtLeastFive(items.Length); return 0;", null)]
    [TestCase("if (items != null && items.Length == 3) return NeedAtLeastFive(items.Length); return 0;", AtLeastFiveViolation)]
    [TestCase("if (items != null && items.Length == 5) return NeedAtLeastFive(items.Length); return 0;", null)]
    [TestCase("if (items != null && items.Length > 5) return NeedBelowFive(items.Length); return 0;", BelowFiveViolation)]
    [TestCase("if (items != null && items.Length < 5) return NeedBelowFive(items.Length); return 0;", null)]
    [TestCase("if (items != null) { int saved = items.Length; if (saved < 5) return NeedAtLeastFive(items.Length); } return 0;", AtLeastFiveViolation)]
    [TestCase(
        "if (items != null) { int saved = items.Length; items = new int[5]; if (saved < 5) return NeedAtLeastFive(items.Length); } return 0;",
        null
    )]
    public async Task LengthComparisonsRefineArbitraryBoundsAndRespectReplacement(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int NeedAtLeastFive(int value) { Contract.Requires(value >= 5); return value; } "
                + "private static int NeedBelowFive(int value) { Contract.Requires(value < 5); return value; } "
                + "public static int Caller(int[]? items) { "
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

    [Test]
    public void NonMarkerComparisonsEvaluateIntervalBoundsAndKeepOverlapsUnknown()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.IntegerType);
        var b = factory.CreateVariable("b", factory.IntegerType);
        var eq = factory.CreateVariable("eq", factory.BooleanType);
        var neq = factory.CreateVariable("neq", factory.BooleanType);
        var lt = factory.CreateVariable("lt", factory.BooleanType);
        var le = factory.CreateVariable("le", factory.BooleanType);
        var gt = factory.CreateVariable("gt", factory.BooleanType);
        var ge = factory.CreateVariable("ge", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), eq, factory.Binary(IrBinaryOperator.Equal, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), neq, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), lt, factory.Binary(IrBinaryOperator.LessThan, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), le, factory.Binary(IrBinaryOperator.LessThanOrEqual, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), gt, factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), ge, factory.Binary(IrBinaryOperator.GreaterThanOrEqual, factory.Variable(a), factory.Variable(b)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(lt));
        var program = builder.Build();
        IrVarId[] vars = [a, b, eq, neq, lt, le, gt, ge];

        var disjoint = new CoreIrAdvisoryInterpreter(program, [.. vars]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(a, IntervalValue.Range(0, 1)).Add(b, IntervalValue.Range(3, 4))
        );
        Assert.That(disjoint.Accepted, Is.True);
        Assert.That(disjoint.Gaps, Is.Empty);
        var d = disjoint.RequireOutput(0);
        Assert.That(d.Values[eq], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(d.Values[neq], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(d.Values[lt], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(d.Values[le], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(d.Values[gt], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(d.Values[ge], Is.EqualTo(IntervalValue.Constant(0)));

        var touching = new CoreIrAdvisoryInterpreter(program, [.. vars]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(a, IntervalValue.Range(0, 2)).Add(b, IntervalValue.Range(2, 4))
        );
        Assert.That(touching.Accepted, Is.True);
        Assert.That(touching.Gaps, Is.Empty);
        var t = touching.RequireOutput(0);
        Assert.That(t.Values[eq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(t.Values[neq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(t.Values[lt], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(t.Values[le], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(t.Values[gt], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(t.Values[ge], Is.EqualTo(IntervalValue.Range(0, 1)));
    }

    [Test]
    public void RefinePropagatesScalarAliasesAndNotEqualEndpointsWithoutMarkers()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        var saved = factory.CreateVariable("saved", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), saved, factory.Variable(x));
        builder.Assume(entry, factory.CreateOperation(), factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(saved), factory.Integer(0)));
        builder.Assume(entry, factory.CreateOperation(), factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(saved), factory.Integer(10)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(x));
        var program = builder.Build();

        var tightened = new CoreIrAdvisoryInterpreter(program, [x, saved]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(x, IntervalValue.Range(0, 10))
        );
        Assert.That(tightened.Accepted, Is.True);
        Assert.That(tightened.Gaps, Is.Empty);
        Assert.That(tightened.RequireOutput(0).Values[x], Is.EqualTo(IntervalValue.Range(1, 9)));

        var interiorHole = new CoreIrAdvisoryInterpreter(program, [x, saved]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(x, IntervalValue.Range(-5, 5))
        );
        Assert.That(interiorHole.Accepted, Is.True);
        Assert.That(interiorHole.Gaps, Is.Empty);
        Assert.That(interiorHole.RequireOutput(0).Values[x], Is.EqualTo(IntervalValue.Range(-5, 5)));
    }

    [Test]
    public void RefineTracksExactSequenceLengthBoundsAndNullness()
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var items = factory.CreateVariable("items", sequenceType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var upper = builder.CreateBlock();
        var lower = builder.CreateBlock();
        builder.Branch(entry, factory.CreateOperation(), factory.Binary(IrBinaryOperator.LessThanOrEqual, factory.Length(factory.Variable(items)), factory.Integer(3)), upper, lower);
        builder.Return(upper, factory.CreateOperation());
        builder.Return(lower, factory.CreateOperation());
        var program = builder.Build();

        var result = new CoreIrAdvisoryInterpreter(program, [items]).Run(ImmutableDictionary<IrVarId, IntervalValue>.Empty);
        Assert.That(result.Accepted, Is.True);
        Assert.That(result.Gaps, Is.Empty);
        Assert.That(result.RequireOutput(1).Cardinality[items].Length, Is.EqualTo(IntervalValue.Range(0, 3)));
        Assert.That(result.RequireOutput(1).Nullness[items], Is.EqualTo(NullnessValue.MaybeNull));
        Assert.That(result.RequireOutput(2).Cardinality[items].Length, Is.EqualTo(IntervalValue.Range(4, null)));
        Assert.That(result.RequireOutput(2).Nullness[items], Is.EqualTo(NullnessValue.NonNull));
    }

    [Test]
    public void CapturedComparisonMarkerUsesLiveOriginAndInvalidatesOnWrite()
    {
        foreach (var overwrite in new[] { false, true })
        {
            var factory = new IrFactory();
            var x = factory.CreateVariable("x", factory.IntegerType);
            var ok = factory.CreateVariable("ok", factory.BooleanType);
            var marker = factory.CreateVariable("marker", factory.BooleanType);
            var builder = new IrProgramBuilder(factory);
            var entry = builder.CreateBlock();
            builder.Assign(entry, factory.CreateOperation(), ok, factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(x), factory.Integer(0)));
            if (overwrite)
            {
                builder.Assign(entry, factory.CreateOperation(), x, factory.Integer(-1));
            }
            builder.Assume(entry, factory.CreateOperation(), factory.Binary(IrBinaryOperator.LessThanOrEqual, factory.Variable(x), factory.Integer(0)));
            var markerAssign = builder.Assign(entry, factory.CreateOperation(), marker, factory.Variable(ok));
            builder.Return(entry, factory.CreateOperation(), factory.Variable(marker));
            var program = builder.Build();

            var result = new CoreIrAdvisoryInterpreter(program, [x, ok, marker]).Run(
                ImmutableDictionary<IrVarId, IntervalValue>.Empty,
                markers: [markerAssign]
            );
            Assert.That(result.Accepted, Is.True);
            Assert.That(result.Gaps, Is.Empty);
            Assert.That(
                result.RequireOutput(0).Values[marker],
                Is.EqualTo(overwrite ? IntervalValue.Range(0, 1) : IntervalValue.Constant(0))
            );
        }
    }

    [Test]
    public void UnsupportedUnsigned64ComparisonIsRejectedConservatively()
    {
        var factory = new IrFactory();
        var ulongType = factory.GetOrCreateIntegerType(64, false);
        var a = factory.CreateVariable("a", ulongType);
        var b = factory.CreateVariable("b", ulongType);
        var lt = factory.CreateVariable("lt", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), lt, factory.Binary(IrBinaryOperator.LessThan, factory.Variable(a), factory.Variable(b)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(lt));
        var program = builder.Build();

        var result = new CoreIrAdvisoryInterpreter(program, [a, b, lt]).Run(ImmutableDictionary<IrVarId, IntervalValue>.Empty);
        Assert.That(result.Accepted, Is.False);
        Assert.That(result.Gaps, Does.Contain("unsupported integer type"));
    }

    [Test]
    public void BooleanComparisonsRespectSingletonAndUnknownIntervals()
    {
        var factory = new IrFactory();
        var a = factory.CreateVariable("a", factory.BooleanType);
        var b = factory.CreateVariable("b", factory.BooleanType);
        var eq = factory.CreateVariable("eq", factory.BooleanType);
        var neq = factory.CreateVariable("neq", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), eq, factory.Binary(IrBinaryOperator.Equal, factory.Variable(a), factory.Variable(b)));
        builder.Assign(entry, factory.CreateOperation(), neq, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(a), factory.Variable(b)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(eq));
        var program = builder.Build();

        var definite = new CoreIrAdvisoryInterpreter(program, [a, b, eq, neq]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(a, IntervalValue.Constant(1)).Add(b, IntervalValue.Constant(0))
        );
        Assert.That(definite.RequireOutput(0).Values[eq], Is.EqualTo(IntervalValue.Constant(0)));
        Assert.That(definite.RequireOutput(0).Values[neq], Is.EqualTo(IntervalValue.Constant(1)));

        var unknown = new CoreIrAdvisoryInterpreter(program, [a, b, eq, neq]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(a, IntervalValue.Constant(1))
        );
        Assert.That(unknown.RequireOutput(0).Values[eq], Is.EqualTo(IntervalValue.Range(0, 1)));
        Assert.That(unknown.RequireOutput(0).Values[neq], Is.EqualTo(IntervalValue.Range(0, 1)));
    }
}
