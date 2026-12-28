using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LongTupleLiteralLoweringTests
{
    [TestCase(
        "int n = 0; try { var t = (n++, n++, n++, n++, n++, n++, n++, n++, x / (x - x)); } catch (System.DivideByZeroException) { return n * 10 + x; } return 0;"
    )]
    [TestCase(
        "int n = x; try { var t = (n++, n, n++, n, n++, n, n++, n, n++, x / (x - x)); } catch (System.DivideByZeroException) { return n; } return 0;"
    )]
    [TestCase(
        "int n = 0; try { var t = (++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, ++n, x / (x - x)); } catch (System.DivideByZeroException) { return n + x; } return 0;"
    )]
    public void ElementsRunInOrderPastTheSeventh(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var expected = subject.Invoke([7]);
        var replay = subject.Execute(lowering, [7]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    [TestCase("int n = 0; var t = (n++, n++, n++, n++, n++, n++, n++, n++); return n;")]
    [TestCase("var t = (x, x, x, x, x, x, x, x, x, x, x, x, x, x, x, x, x); return x;")]
    public void ALongLiteralLowersExactly(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ASourceDefinedNestedTupleKeepsTheRefusal()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var t = (x, 2, 3, 4, 5, 6, 7, 8); return x; }",
            "namespace System { public struct ValueTuple<T> { public T Item1; " + "public ValueTuple(T a) { throw new Exception(); } } }"
        );

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
