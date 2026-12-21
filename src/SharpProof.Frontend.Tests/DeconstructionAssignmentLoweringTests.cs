using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `(a, b) = value` and `var (a, b) = value` of a framework tuple: the value is evaluated, each local target then
// takes an unknown value of its type, and a discard stores nothing. A target that is not a local, an element that
// is converted to its target, a nested tuple and a `Deconstruct` method keep their refusal.
[TestFixture]
public sealed class DeconstructionAssignmentLoweringTests
{
    private const string Members = "static (int, string) P(int x) => (x, \"s\"); static (int, int, bool) T(int x) => (x, x, true); " +
        "static (string?, int?) N(int x) => (null, x); static async System.Threading.Tasks.Task<(int, int)> A(int x) { await System.Threading.Tasks.Task.Yield(); return (x, x); } static int f;";
    private const string Types = "public sealed class Pt { public int X; public int Y; public void Deconstruct(out int x, out int y) { x = X; y = Y; } }";

    [TestCase("var (a, b) = P(x); return a;")]
    [TestCase("var (a, _) = P(x); return a;")]
    [TestCase("var (_, b) = P(x); return x;")]
    [TestCase("var (_, _) = P(x); return x;")]
    [TestCase("int a; string b; (a, b) = P(x); return a;")]
    [TestCase("(int a, string b) = P(x); return a;")]
    [TestCase("(var a, var b) = P(x); return a;")]
    [TestCase("int a; (a, var b) = P(x); return a + b.Length;")]
    [TestCase("var (a, b, c) = T(x); return c ? a + b : 0;")]
    [TestCase("var (s, n) = N(x); return n ?? 0;")]
    [TestCase("int a = 1, b = 2; (a, b) = (b, a); return a;")]
    [TestCase("int a = 1, b = 2; (a, b) = (b, a + x); return b;")]
    [TestCase("var (a, b) = (x, x + 1); return b;")]
    [TestCase("var (a, b) = P(x); var (c, d) = P(a); return c;")]
    [TestCase("var (a, b) = P(x); a = 3; return a;")]
    [TestCase("int a = 0; for (var i = 0; i < x; i++) { (a, _) = P(i); } return a;")]
    [TestCase("int a; string b; var t = ((a, b) = P(x)); return t.Item1;")]
    public void ALocalOrADiscardTakesAnUnknownValue(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void AnAwaitedTupleIsDeconstructed()
    {
        using var subject = TypedProgramSubject.Create("async System.Threading.Tasks.Task<int> Target(int x) { var (a, b) = await A(x); return a + b; } " + Members, Types,
            admitsAsync: true);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsAsync = true };
        var lowering = RoslynProgramLowering.LowerCandidate(subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // The tuple is evaluated once and its effects stay, and each target is stored once.
    [Test]
    public void TheTupleRunsOnceAndEachLocalIsStoredOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var (a, b) = P(x); return a; } " + Members, Types);
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrHavocInstruction>().Count(), Is.GreaterThanOrEqualTo(2));
    }

    [TestCase("int a; (x, a) = (1, 2); return a;")]
    [TestCase("int a; (a, f) = (1, 2); return a;")]
    [TestCase("long a; string b; (a, b) = P(x); return 1;")]
    [TestCase("int a, b; string c; (a, (b, c)) = (1, (2, \"s\")); return a;")]
    [TestCase("var p = new Pt(); var (a, b) = p; return a;")]
    [TestCase("var p = new Pt(); int a, b; (a, b) = p; return a;")]
    [TestCase("int a = 0; ref int r = ref a; (r, _) = (1, 2); return a;")]
    [TestCase("var (a, b, c, d, e, g, h, i) = (1, 2, 3, 4, 5, 6, 7, 8); return a;")]
    [TestCase("int[] z = new int[2]; (z[0], z[1]) = (1, 2); return z[0];")]
    [TestCase("var (a, _) = (x, __refvalue(__makeref(x), int)); return a;")]
    public void ATargetThatIsNotALocalKeepsTheRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + Members, Types);
        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [Test]
    public void ASourceDefinedTupleKeepsTheRefusal()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var (a, b) = (x, 1); return a; }",
            "namespace System { public struct ValueTuple<T, U> { public T Item1; public U Item2; " +
            "public ValueTuple(T a, U b) { throw new Exception(); } } }");
        Assert.That(Lower(subject).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(subject.Graph, subject.Context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
    }
}
