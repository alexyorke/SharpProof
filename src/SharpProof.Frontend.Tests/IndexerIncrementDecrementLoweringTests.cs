using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Regression: UnsupportedOperationKind: Decrement of System_Int32 to indexer
// (and the symmetric increment). An increment/decrement whose target is an
// indexer property must lower like a compound assignment to the same indexer:
// evaluate the receiver and arguments once, read once, apply the step, write
// back through the setter (or the modeled collection body).
[TestFixture]
public sealed class IndexerIncrementDecrementLoweringTests
{
    private const string Types =
        "public sealed class Acc { int v; int calls; "
        + "public int this[int i] { get { calls++; return v + i; } set { calls += 10; v = value * 10 + i; } } "
        + "public int Calls => calls; } "
        + "public sealed class Box { int v; "
        + "public int this[int i] { get { return v; } set { v = value; } } }";

    [TestCase("var a = new Acc(); a[2]--; return a[0] * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a[2] = 5; var r = a[2]--; return r * 10000 + a[0] * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a[3] = 5; var r = --a[3]; return r * 10000 + a[0] * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a[1]++; return a[0] * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a[1] = 4; var r = a[1]++; return r * 10000 + a[0] * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a[1] = 4; var r = ++a[1]; return r * 10000 + a[0] * 100 + a.Calls;")]
    [TestCase("int i = 1; var a = new Acc(); var r = a[i++]--; return r * 10000 + i * 1000 + a.Calls * 10 + a[0];")]
    [TestCase("int i = 1; var a = new Acc(); a[i++]--; a[i++]++; return i * 1000 + a[0] * 10 + a.Calls;")]
    [TestCase("Acc? a = null; int i = 0; try { a![i++]--; } catch (System.NullReferenceException) { i = 5; } return i;")]
    [TestCase("var b = new Box(); b[0] = int.MinValue; int r = 0; try { checked { --b[0]; } } catch (System.OverflowException) { r = 1; } return r * 10 + (b[0] == int.MinValue ? 1 : 0);")]
    [TestCase("var b = new Box(); b[0] = int.MaxValue; b[0]++; return b[0] == int.MinValue ? 1 : 0;")]
    public void AnIndexerIncrementOrDecrementRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    private const string Shapes =
        "public class Other { public int this[int i] { get { return i; } set { } } } "
        + "public sealed class ByteBox { public byte this[int i] { get { return 0; } set { } } }";

    [TestCase("void Target(System.Collections.Generic.List<int> xs, int i) { xs[i]--; }")]
    [TestCase("int Target(System.Collections.Generic.List<int> xs, int i) { return xs[i]--; }")]
    [TestCase("int Target(System.Collections.Generic.List<int> xs, int i) { return --xs[i]; }")]
    [TestCase("void Target(System.Collections.Generic.List<int> xs, int i) { xs[i]++; }")]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, int> d, int key) { d[key]--; }")]
    [TestCase("int Target(System.Collections.Generic.Dictionary<int, int> d, int key) { return d[key]--; }")]
    [TestCase("void Target(Other o, int i) { o[i]--; }")]
    [TestCase("int Target(Other o, int i) { return --o[i]; }")]
    [TestCase("void Target(System.Collections.Generic.IList<int> xs, int i) { xs[i]--; }")]
    [TestCase("void Target(int[] a, int i) { System.Collections.Generic.IList<int> xs = a; xs[i]--; }")]
    [TestCase("void Target(ByteBox b, int i) { b[i]--; }")]
    public void AMetadataOrSourceIndexerDecrementIsAdmitted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Shapes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
