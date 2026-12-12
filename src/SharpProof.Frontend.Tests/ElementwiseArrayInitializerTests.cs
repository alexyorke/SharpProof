using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An initializer of a bool, integer or enum array runs its elements in order,
// after the array is allocated. Each case runs the compiled method and replays
// its lowering on the same inputs.
[TestFixture]
public sealed class ElementwiseArrayInitializerTests
{
    private static readonly (int A, int B)[] Inputs = [(3, 5), (-4, 2), (6, 0)];

    [TestCase("int Target(int a, int b) { var x = new[] { a, b }; return x[0] * 10 + x[1]; }")]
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
            { Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero)); }
            else
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
                Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
            }
        }
    }

    // A reference element would let the array hold an object, and a spread
    // enumerates another collection, so neither is lowered this way.
    [TestCase("int Target(int a) { var x = new object[] { a }; return x.Length; }")]
    [TestCase("int Target(string s) { var x = new[] { s }; return x.Length; }")]
    [TestCase("int Target(int a) { var s = new int[2]; int[] x = [a, .. s]; return x.Length; }")]
    public void ReferenceElementsAndSpreadsStayIncomplete(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.Lower().IsExact, Is.False);
    }
}
