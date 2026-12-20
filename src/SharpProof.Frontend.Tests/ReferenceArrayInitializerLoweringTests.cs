using System.Collections.Immutable;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An array initializer or collection expression of class, interface, string or object elements allocates the array,
// then evaluates each element and stores it, in order. The stored values are not kept: each store names the array
// the body allocated and forgets memory. A spread, an array of arrays, a struct element and a collection that is
// not an array keep their refusal.
[TestFixture]
public sealed class ReferenceArrayInitializerLoweringTests
{
    private const string Members = "static string Name(int n) => n > 0 ? \"pos\" : \"neg\";";
    private const string Types = "public class Base { } public sealed class Derived : Base { } public struct Cell { public int N; }";

    private static readonly (int A, int B)[] Inputs = [(3, 5), (-4, 2), (6, 0)];

    [TestCase("int Target(int a, int b) { var x = new object[] { a++, a++, b }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { Name(a), Name(b) }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a, int b) { string[] x = [Name(a), Name(b), \"c\"]; return x.Length * 100 + b; }")]
    [TestCase("int Target(int a, int b) { var x = new Base[] { new Derived(), new Base(), null }; return x.Length * 10 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { a, \"c\", null, b }; return x.Length * 10 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new System.IDisposable[] { null, null }; return x.Length + a; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { a / b, a }; return x.Length; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { Name(a / b) }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { Name(a), Name(b) }; var y = new object[] { x, a }; return y.Length * 10 + x.Length; }")]
    public void ElementsAreEvaluatedInOrderAndTheLengthIsTheirCount(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + " " + Members, Types);
        var lowering = Lower(subject);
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

    // The array is allocated before its elements run and each element is one write that names it.
    [Test]
    public void EachElementIsOneElementWriteOfTheAllocatedArray()
    {
        using var subject = TypedProgramSubject.Create("int Target(int a) { var x = new object[] { Name(a), \"s\", null }; return x.Length; } " + Members, Types);
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Element).ToImmutableArray();
        Assert.That(writes, Has.Length.EqualTo(3));
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(static allocation => allocation.Length != null), Is.GreaterThanOrEqualTo(1));
    }

    [TestCase("int Target(int a) { object[] x = [.. new object[1], a]; return x.Length; }")]
    [TestCase("int Target(int a) { var x = new object[][] { new object[1] }; return x.Length; }")]
    [TestCase("int Target(int a) { var x = new Cell[] { new Cell(), default }; return x.Length; }")]
    [TestCase("int Target(int a) { var x = new object[] { new { A = a } }; return x.Length; }")]
    [TestCase("int Target(int a) { var x = new object[,] { { a, a } }; return x.Length; }")]
    [TestCase("int Target(int a) { System.Collections.Generic.List<string> x = [\"a\", Name(a)]; return x.Count; }")]
    [TestCase("int Target(int a) { System.Collections.Generic.IEnumerable<string> x = [Name(a)]; return 1; }")]
    public void ASpreadAnArrayOfArraysAStructAndANonArrayKeepTheirRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + " " + Members, Types);
        Assert.That(Lower(subject).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(subject.Graph, subject.Context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
    }
}
