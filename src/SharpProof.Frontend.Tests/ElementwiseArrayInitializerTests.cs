using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ElementwiseArrayInitializerTests
{
    private static readonly (int A, int B)[] Inputs = [(3, 5), (-4, 2), (6, 0)];

    [TestCase("int Target(int a, int b) { var x = new[] { a, b }; return x[0] * 10 + x[1]; }")]
    [TestCase("int Target(int a, int b) { var x = new int[1, 2][] { { new[] { a++ }, new[] { a / b } } }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new int[] { a + b, a - b, 7 }; return x[0] * 100 + x[1] * 10 + x[2]; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { a++, a++, b }; return x[0] * 100 + x[1] * 10 + a; }")]
    [TestCase("int Target(int a, int b) { int[] x = [a, b]; return x[0] * 10 + x[1] + x.Length; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { a / b, b }; return x[0] + x.Length; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { a > 0 ? a : b, b }; return x[0] * 10 + x[1]; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { a, 1 }; var y = new[] { x[0] + x[1], b }; return y[0] * 10 + y[1]; }")]
    public void ElementsAreStoredInOrder(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var (a, b) in Inputs)
        {
            var expected = subject.Invoke([a, b]);
            var replay = subject.Execute(lowering, [a, b]);
            Assert.That(replay.ConsumedApproximation, Is.False);
            if (expected is DivideByZeroException)
            {
                Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
            }
            else
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
                Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
            }
        }
    }

    [TestCase("int Target(int a) { var s = new int[2]; int[] x = [a, .. s]; return x.Length; }")]
    public void SpreadsStayIncomplete(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.Lower().IsExact, Is.False);
    }
}
