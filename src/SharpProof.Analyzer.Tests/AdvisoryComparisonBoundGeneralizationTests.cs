using System.Collections.Immutable;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Dataflow;
using SharpProof.Ir;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryComparisonBoundGeneralizationTests
{
    private const string AboveThreeViolation = "Call to 'Need' violates precondition 'value > 3'";

    [Test]
    public void VariableBoundRefinesScalarAndProvesGuardedComparison()
    {
        var (x, y, marker, program) = ComparisonProgram(IrBinaryOperator.LessThan);

        var result = new CoreIrAdvisoryInterpreter(program, [x, y, marker]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(x, IntervalValue.Range(0, 10)).Add(y, IntervalValue.Constant(3))
        );

        Assert.That(result.Accepted, Is.True);
        Assert.That(result.Gaps, Is.Empty);
        Assert.That(result.RequireOutput(0).Values[x], Is.EqualTo(IntervalValue.Range(0, 2)));
        Assert.That(result.RequireOutput(0).Values[marker], Is.EqualTo(IntervalValue.Constant(1)));
    }

    [Test]
    public void VariableBoundRefutesTheOppositeComparison()
    {
        var (x, y, marker, program) = ComparisonProgram(IrBinaryOperator.GreaterThan);

        var result = new CoreIrAdvisoryInterpreter(program, [x, y, marker]).Run(
            ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(x, IntervalValue.Range(0, 10)).Add(y, IntervalValue.Constant(3))
        );

        Assert.That(result.Accepted, Is.True);
        Assert.That(result.Gaps, Is.Empty);
        Assert.That(result.RequireOutput(0).Values[x], Is.EqualTo(IntervalValue.Range(4, 10)));
        Assert.That(result.RequireOutput(0).Values[marker], Is.EqualTo(IntervalValue.Constant(0)));
    }

    [Test]
    public void BooleanLiteralBoundRefinesFlag()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var marker = factory.CreateVariable("marker", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assume(entry, factory.CreateOperation(), factory.Binary(IrBinaryOperator.Equal, factory.Variable(flag), factory.Boolean(true)));
        builder.Assign(entry, factory.CreateOperation(), marker, factory.Variable(flag));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(marker));
        var program = builder.Build();

        var result = new CoreIrAdvisoryInterpreter(program, [flag, marker]).Run(ImmutableDictionary<IrVarId, IntervalValue>.Empty);

        Assert.That(result.Accepted, Is.True);
        Assert.That(result.Gaps, Is.Empty);
        Assert.That(result.RequireOutput(0).Values[flag], Is.EqualTo(IntervalValue.Constant(1)));
        Assert.That(result.RequireOutput(0).Values[marker], Is.EqualTo(IntervalValue.Constant(1)));
    }

    [TestCase("if (items.Length < x) return Need(x); return 0;", null)]
    [TestCase("if (x < items.Length) return Need(x); return 0;", AboveThreeViolation)]
    public async Task LengthBoundGuardProvesPreconditionAndViolationIsReported(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 3); return value; } "
                + "public static int Caller(int x) { var items = new int[4]; "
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

    private static (IrVarId X, IrVarId Y, IrVarId Marker, IrProgram Program) ComparisonProgram(IrBinaryOperator assumption)
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        var y = factory.CreateVariable("y", factory.IntegerType);
        var marker = factory.CreateVariable("marker", factory.BooleanType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assume(entry, factory.CreateOperation(), factory.Binary(assumption, factory.Variable(x), factory.Variable(y)));
        builder.Assign(entry, factory.CreateOperation(), marker, factory.Binary(IrBinaryOperator.LessThan, factory.Variable(x), factory.Variable(y)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(marker));
        return (x, y, marker, builder.Build());
    }
}
