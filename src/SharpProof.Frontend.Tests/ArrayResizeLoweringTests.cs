using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ArrayResizeLoweringTests
{
    [TestCase("var a = new[] { x, 2 }; var old = a; System.Array.Resize(ref a, 2); a[1] = 9; return old[1];")]
    [TestCase("var a = new[] { x, 2 }; var old = a; System.Array.Resize(ref a, 3); a[1] = 9; return old[1] + a[0] + a[2];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(ref a, 1); return a[0] + a.Length;")]
    [TestCase("int[] a = null; System.Array.Resize(ref a, 0); return a.Length;")]
    [TestCase("int[] a = null; System.Array.Resize(ref a, 3); return a[1] + a.Length;")]
    [TestCase("var a = new[] { x }; System.Array.Resize(ref a, (a = new[] { 7, 8 }).Length); return a[1];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(newSize: 1, array: ref a); return a[0];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(ref a, x); return a.Length;")]
    [TestCase("object[] a = new object[1]; System.Array.Resize(ref a, x); return a.Length;")]
    public void ResizingLocalsMatchesTheRuntime(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var input in new[] { 0, 1, 2, 3 })
        {
            var expected = subject.Invoke([input]);
            var replay = subject.Execute(lowering, [input]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    [Test]
    public void ASizeFaultLeavesTheLocalUntouched()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(int x)
            {
                var a = new[] { 2 };
                try { System.Array.Resize(ref a, 1 / x); }
                catch (System.DivideByZeroException) { return a[0]; }
                return a.Length;
            }
            """);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(2)));
    }

    [Test]
    public void NegativeSizeFaultsBeforeAllocationAndWriteback()
    {
        using var subject = TypedProgramSubject.Create("void Target(int n) { int[] a = null; System.Array.Resize(ref a, n); }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([-1]), Is.TypeOf<ArgumentOutOfRangeException>());
        var throws = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(throws.Any(static instruction => instruction.ExceptionKind == IrExceptionKind.ArgumentOutOfRange), Is.True);
    }

    [TestCase("void Target(int[] a) { System.Array.Resize(ref a, 1); }")]
    [TestCase("void Target() { var a = new int[1]; ref var alias = ref a; System.Array.Resize(ref alias, 2); }")]
    [TestCase("void Target() { int[][] a = null; System.Array.Resize(ref a, 1); }")]
    [TestCase("void Target() { decimal[] a = null; System.Array.Resize(ref a, 1); }")]
    [TestCase("void Target() { int[] a = null; System.Array.Resize(ref a, 1); System.Func<int> f = () => a.Length; }")]
    [TestCase("void Target(int n) { int[] a = null; System.Array.Resize(ref a, __refvalue(__makeref(n), int)); }")]
    public void UnsupportedStorageElementsAndSizesKeepTheirRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }
}
