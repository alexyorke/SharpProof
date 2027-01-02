using System.Collections.Immutable;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class UnsupportedScalarBoundaryTests
{
    [Test]
    public async Task ReferenceArrayElementEncodesAndReplaysNullAndNonNullWitnesses()
    {
        var factory = new IrFactory();
        var arrayType = factory.GetOrCreateSequenceType(factory.ObjectType);
        var array = factory.CreateVariable("objects", arrayType);
        var element = factory.SequenceAccess(factory.Variable(array), factory.Integer(0));
        var isNull = factory.Binary(IrBinaryOperator.Equal, element, factory.Null(factory.ObjectType));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(backend);
        var token = TestContext.CurrentContext.CancellationToken;

        var nullOutcome = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                [new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(factory.Variable(array)), factory.Integer(0)),
                    new LoweredJustification(factory.CreateOperation()))],
                new Goal(factory, isNull, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [array]),
            token);
        Assert.That(nullOutcome, Is.TypeOf<ProvenOutcome>());

        var nonNullOutcome = await kernel.VerifyAsync(
            new VerificationQuery(factory, [], new Goal(factory, isNull, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [array]),
            token);
        Assert.That(nonNullOutcome, Is.TypeOf<RefutedOutcome>());
    }

    [Test]
    public async Task CovariantReferenceArrayViewsShareElementStorage()
    {
        var factory = new IrFactory();
        var stringsType = factory.GetOrCreateSequenceType(factory.StringType);
        var objectsType = factory.GetOrCreateSequenceType(factory.ObjectType);
        var strings = factory.CreateVariable("strings", stringsType);
        var objects = factory.CreateVariable("objects", objectsType);
        var s = factory.Variable(strings);
        var o = factory.Variable(objects);
        var s0 = factory.SequenceAccess(s, factory.Integer(0));
        var o0 = factory.SequenceAccess(o, factory.Integer(0));
        var op = factory.CreateOperation();
        var assumptions = ImmutableArray.Create(
            new Assumption(factory, factory.Binary(IrBinaryOperator.NotEqual, s, factory.Null(stringsType)), new LoweredJustification(op)),
            new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(s), factory.Integer(1)), new LoweredJustification(op)),
            new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Cast(factory.ObjectType, s), factory.Cast(factory.ObjectType, o)), new LoweredJustification(op)),
            new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, s0, factory.String("hi")), new LoweredJustification(op)));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(backend);
        var token = TestContext.CurrentContext.CancellationToken;

        var proven = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                assumptions,
                new Goal(factory, factory.Binary(IrBinaryOperator.Equal, factory.Cast(factory.ObjectType, s0), o0),
                    ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [strings, objects]),
            token);
        Assert.That(proven, Is.TypeOf<ProvenOutcome>());

        var refuted = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                [
                    new Assumption(factory, factory.Binary(IrBinaryOperator.NotEqual, s, factory.Null(stringsType)), new LoweredJustification(op)),
                    new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(s), factory.Integer(1)), new LoweredJustification(op)),
                    new Assumption(factory, factory.Binary(IrBinaryOperator.NotEqual, o, factory.Null(objectsType)), new LoweredJustification(op)),
                    new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(o), factory.Integer(1)), new LoweredJustification(op)),
                    new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, s0, factory.String("hi")), new LoweredJustification(op)),
                    new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, o0, factory.Null(factory.ObjectType)), new LoweredJustification(op)),
                ],
                new Goal(factory, factory.Binary(IrBinaryOperator.Equal, factory.Cast(factory.ObjectType, s0), o0),
                    ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [strings, objects]),
            token);
        Assert.That(refuted, Is.TypeOf<RefutedOutcome>());

        var aliasConflict = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                assumptions.Add(new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, o0, factory.Null(factory.ObjectType)),
                    new LoweredJustification(op))),
                new Goal(factory, factory.Boolean(false), ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [strings, objects]),
            token);
        Assert.That(aliasConflict, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task StringArrayElementLengthAndEqualityRoundTrip()
    {
        var factory = new IrFactory();
        var arrayType = factory.GetOrCreateSequenceType(factory.StringType);
        var array = factory.CreateVariable("strings", arrayType);
        var first = factory.SequenceAccess(factory.Variable(array), factory.Integer(0));
        var op = factory.CreateOperation();
        var assumptions = ImmutableArray.Create(
            new Assumption(factory, factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(array), factory.Null(arrayType)), new LoweredJustification(op)),
            new Assumption(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(factory.Variable(array)), factory.Integer(1)), new LoweredJustification(op)),
            new Assumption(factory, factory.Binary(IrBinaryOperator.StringEquals, first, factory.String("abc")), new LoweredJustification(op)));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var kernel = new ProofKernel(backend);
        var token = TestContext.CurrentContext.CancellationToken;

        var proven = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                assumptions,
                new Goal(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(first), factory.Integer(3)),
                    ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [array]),
            token);
        Assert.That(proven, Is.TypeOf<ProvenOutcome>());

        var refuted = await kernel.VerifyAsync(
            new VerificationQuery(
                factory,
                assumptions,
                new Goal(factory, factory.Binary(IrBinaryOperator.Equal, factory.Length(first), factory.Integer(4)),
                    ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
                [array]),
            token);
        Assert.That(refuted, Is.TypeOf<RefutedOutcome>());
    }

    [Test]
    public async Task ObjectUnboxingDoesNotAcquireAnUnjustifiedIntegerValue()
    {
        var factory = new IrFactory();
        var boxed = factory.CreateVariable("boxed", factory.ObjectType);
        var value = factory.Cast(factory.IntegerType, factory.Variable(boxed));
        var predicate = factory.Binary(IrBinaryOperator.Equal, value, factory.Integer(0));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var result = await backend.CheckAsync(Query(factory, predicate), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
    }

    [TestCase(8)]
    [TestCase(16)]
    public async Task UnpromotedNarrowShiftDoesNotUseClrCountMasking(int width)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, true);
        var value = factory.CreateVariable("value", type);
        var count = factory.CreateVariable("count", type);
        var shift = factory.Binary(IrBinaryOperator.ShiftLeft, factory.Variable(value), factory.Variable(count));
        var predicate = factory.Binary(IrBinaryOperator.Equal, shift, factory.Integer(type, 0));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var result = await backend.CheckAsync(Query(factory, predicate), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
    }

    [Test]
    public async Task TotalZeroDividendRemainderIsZeroIncludingZeroDivisor()
    {
        var factory = new IrFactory();
        var divisor = factory.CreateVariable("divisor", factory.IntegerType);
        var remainder = factory.Binary(IrBinaryOperator.Remainder, factory.Integer(0), factory.Variable(divisor));
        var predicate = factory.Binary(IrBinaryOperator.Equal, remainder, factory.Integer(0));
        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(backend).VerifyAsync(Query(factory, predicate), TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
    }

    private static VerificationQuery Query(IrFactory factory, IrTerm predicate)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(predicate);
        return new(factory, [], new Goal(factory, predicate, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)));
    }
}
