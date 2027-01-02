using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DecimalOperatorLoweringTests
{
    [TestCase("var values = new decimal[] { 0.25m, n++, n++ };")]
    [TestCase("decimal[] values = [0.25m, n++, n++];")]
    [TestCase("var values = new double[] { 0.25d, n++, n++ };")]
    [TestCase("double[] values = [0.25d, n++, n++];")]
    [TestCase("var values = new float[] { 0.25f, n++, n++ };")]
    [TestCase("float[] values = [0.25f, n++, n++];")]
    public void FloatingArrayInitializerKeepsLengthAndExpressionOrder(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create("int Target(int n) { " + declaration + " return values.Length * 10 + n; }");
        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var stores = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static store => store.Region == IrWriteRegion.Element)
            .ToArray();

        Assert.That(stores, Has.Length.EqualTo(3));
        foreach (var store in stores)
        {
            Assert.That(store.Target, Is.Not.Null);
            Assert.That(store.Value, Is.Null);
        }

        Assert.That(subject.Invoke([5]), Is.EqualTo(37));

        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding => subject.Value(binding.Entry, 5)
        );
        var factory = subject.Factory;
        var options = new IrProgramReplayOptions(request =>
            factory.GetTypeInfo(factory.GetVariableInfo(request.Variable).Type).CreateDefaultValue(factory)
        );
        var replay = new IrProgramInterpreter(factory).Execute(
            lowering.Program,
            inputs,
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(37)));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [TestCase("decimal")]
    [TestCase("double")]
    [TestCase("float")]
    public void FloatingArrayInitializerPropagatesTheFirstElementFault(string elementType)
    {
        ArgumentNullException.ThrowIfNull(elementType);

        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { try { var values = new "
                + elementType
                + "[] { 10 / n, n++ }; return values.Length; } "
                + "catch (System.DivideByZeroException) { return n; } }"
        );
        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([0]), Is.Zero);

        var replay = subject.Execute(lowering, [0]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(System.Numerics.BigInteger.Zero));
    }

    [TestCase("a / 2m", false)]
    [TestCase("a /= -1m", false)]
    [TestCase("0.5m * a", false)]
    [TestCase("a *= -0.5m", false)]
    [TestCase("a % 5m", false)]
    [TestCase("a %= -100m", false)]
    [TestCase("0m - a", false)]
    [TestCase("a += 0m", false)]
    [TestCase("a / 0.5m", true)]
    [TestCase("a *= 2m", true)]
    [TestCase("a + 0.5m", true)]
    public void DecimalMagnitudeDeterminesOverflow(string expression, bool mayOverflow)
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var subject = TypedProgramSubject.Create("decimal Target(decimal a) => " + expression + ";");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var faults = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(faults.SingleOrDefault()?.ExceptionKind, Is.EqualTo(mayOverflow ? IrExceptionKind.Overflow : null));
        if (mayOverflow)
        {
            Assert.That(subject.Invoke([decimal.MaxValue]), Is.TypeOf<OverflowException>());
            return;
        }
        foreach (var amount in new[] { decimal.MinValue, -1e-28m, 0m, 1e-28m, decimal.MaxValue })
        {
            Assert.That(subject.Invoke([amount]), Is.TypeOf<decimal>());
        }
    }

    [TestCase("decimal Target(decimal x, decimal y) => -x * y / 2 % +y - 1;")]
    [TestCase("bool Target(decimal x, decimal y) => x < y || x <= y || x > y || x >= y || x == y || x != y;")]
    [TestCase("bool Target(decimal x) => x is < 0 or > 1 and not 2 || x is 3;")]
    [TestCase("decimal Target(decimal x, int n) { x += n; x -= 1; x *= x; x /= n; x %= 2; x++; --x; return x; }")]
    [TestCase("decimal Target(decimal[] a, int i) { a[i] += 2; ++a[i]; return a[i]++; }")]
    [TestCase("decimal Target(System.Span<decimal> s, int i) { s[i] *= 2; return s[i]--; }")]
    [TestCase(
        "decimal Target(Box b) { b.F += 1; b.F++; b.P -= 2; b.P--; return b.F + b.P; } public sealed class Box { public decimal F; public decimal P { get; set; } }"
    )]
    [TestCase(
        "decimal? Target(Box b) { b.F += 1m; b.F++; b.P -= 2m; b.P--; return b.F + b.P; } public sealed class Box { public decimal? F; public decimal? P { get; set; } }"
    )]
    [TestCase("decimal? Target(decimal?[] a, int i) { a[i] += 1m; return a[i]++; }")]
    [TestCase("decimal? Target(System.Span<decimal?> s, int i) { s[i] *= 2m; return s[i]--; }")]
    [TestCase("decimal Target(decimal? x) => (-x) ?? 0;")]
    [TestCase("bool Target(decimal? x) => x > 1;")]
    [TestCase("decimal Target(decimal? x) { x += 1; return x ?? 0; }")]
    [TestCase("decimal Target(decimal? x) { x++; return x ?? 0; }")]
    [TestCase("float Target(float? x) { x++; return x ?? 0f; }")]
    [TestCase("double Target(double? x) { --x; return x ?? 0d; }")]
    [TestCase("decimal? Target(decimal? x, decimal? y) { x *= y; x -= y; return x; }")]
    [TestCase("decimal? Target(decimal? t, bool h) { t += h ? 1.5m : 2.5m; return t; }")]
    public void DecimalOperatorsLower(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase("decimal Target(decimal? x) { x++; return x ?? 0; }", nameof(IrExceptionKind.Overflow))]
    [TestCase("double Target(double? x) { x++; return x ?? 0d; }", null)]
    [TestCase("float Target(float? x) { x--; return x ?? 0f; }", null)]
    public void LiftedFloatingIncrementPreservesDecimalOverflowFault(string member, string? expectedFault)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var faults = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(faults.SingleOrDefault()?.ExceptionKind.ToString(), Is.EqualTo(expectedFault));
    }

    [TestCase("void Target(decimal?[] a) { a[0]++; }", nameof(IrExceptionKind.Overflow))]
    [TestCase("void Target(decimal?[] a) { a[0] += 1m; }", nameof(IrExceptionKind.Overflow))]
    [TestCase("void Target(decimal?[] a) { a[0] /= 0m; }", nameof(IrExceptionKind.DivideByZero))]
    public void LiftedDecimalArrayMutationPreservesWriteAndFault(string member, string expectedFault)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Element),
            Is.True
        );
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(fault => fault.ExceptionKind.ToString() == expectedFault),
            Is.True
        );
    }
}
