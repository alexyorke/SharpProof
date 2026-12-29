using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UserCompoundAssignmentLoweringTests
{
    private const string Types =
        "public readonly struct R { public readonly int V; public R(int v) { V = v; } "
        + "public static R operator +(R a, R b) => new R(a.V * 10 + b.V); "
        + "public static R operator -(R a, int b) => new R(checked(a.V - b)); } "
        + "public struct M { public int V; public static M operator *(M a, int b) { a.V = a.V * b; return a; } } "
        + "public sealed class N { public int V; public static N operator +(N a, int b) { var n = new N(); n.V = a.V + b; return n; } } "
        + "public readonly struct In { public readonly int V; public In(int v) { V = v; } "
        + "public static In operator +(in In a, int b) => new In(a.V + b); "
        + "public static int operator -(in In a) => -a.V; "
        + "public static bool operator <(In a, In b) => a.V < 3 / b.V; "
        + "public static bool operator >(In a, In b) => a.V > b.V; "
        + "public static bool operator ==(in In a, in In b) => a.V == b.V; "
        + "public static bool operator !=(in In a, in In b) => a.V != b.V; } "
        + "public readonly struct Widened { public readonly int V; public Widened(int v) { V = v; } "
        + "public static implicit operator int(Widened w) => w.V; public static Widened operator +(Widened a, long b) => a; "
        + "public static int operator -(Widened a, int b) => a.V - b; public static implicit operator Widened(int v) => new Widened(v); } ";

    [TestCase("int Target(int x) { var r = new R(x); r += new R(2); return r.V; }")]
    [TestCase("int Target(int x) { var r = new R(x); r += r; return r.V; }")]
    [TestCase("int Target(int x) { var r = new R(x); r += (r = new R(7)); return r.V; }")]
    [TestCase("int Target(int x) { var r = new R(x); r += x > 0 ? new R(1) : new R(2); return r.V; }")]
    [TestCase("int Target(int x) { return Add(new R(x)); } static int Add(R r) { r += new R(4); return r.V; }")]
    [TestCase("int Target(int x) { var r = new R(x); var copy = r; r -= 1; return r.V * 100 + copy.V; }")]
    [TestCase("int Target(int x) { var m = new M(); m.V = x; var copy = m; m *= 3; return m.V * 100 + copy.V; }")]
    [TestCase("int Target(int x) { var n = new N(); n.V = x; var same = n; n += 5; return n.V * 100 + same.V; }")]
    [TestCase("int Target(int x) { var r = new R(x); return (r += new R(2)).V; }")]
    [TestCase("int Target(int x) { var w = new Widened(x); w += 1L; return w.V; }")]
    [TestCase("int Target(int x) { var i = new In(x); i += 1; return i.V; }")]
    [TestCase("int Target(int x) { var i = new In(x); i += (i = new In(7)).V; return i.V; }")]
    [TestCase("int Target(int x) { var i = new In(x); return i == i ? 1 : 0; }")]
    [TestCase("int Target(int x) { var i = new In(x); return -i; }")]
    [TestCase("int Target(int x) { var i = new In(x); return (i + 1).V; }")]
    [TestCase("int Target(int x) { var i = new In(x); var j = new In(3); return i == j ? 1 : 0; }")]
    [TestCase("int Target(int x) { return new In(x) != new In(3) ? 1 : 0; }")]
    [TestCase("int Target(int x) { var i = new In(x); return i == (i = new In(7)) ? 1 : 0; }")]
    [TestCase("int Target(int x) { var i = new In(x); return (i + (i = new In(7)).V).V; }")]
    [TestCase("int Target(int x) { In? a = x > 0 ? new In(x) : null; In? b = x < 0 ? null : new In(3); return a == b ? 1 : 0; }")]
    [TestCase("int Target(int x) { In? a = x > 0 ? new In(x) : null; In? b = x < 0 ? null : new In(3); return a != b ? 1 : 0; }")]
    [TestCase("int Target(int x) { In? a = x > 0 ? new In(x) : null; return a == (a = new In(3)) ? 1 : 0; }")]
    [TestCase("int Target(int x) { In? a = null; In? b = new In(0); return a < b ? 1 : 0; }")]
    [TestCase("int Target(int x) { In? a = null; In? b = null; if (a > (b = new In(x))) return -1; return b.Value.V; }")]
    [TestCase("int Target(int x) { In? a = new In(x); In? b = new In(2); return a > b ? 1 : 0; }")]
    public void ASourceOperatorReplaysAsCompiled(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var argument in new[] { -3, 0, 3 })
        {
            var replay = subject.Execute(lowering, [argument]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([argument])!)));
        }
    }

    [Test]
    public void ALiftedComparisonCanThrowWhenBothOperandsArePresent()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(int x) { In? a = new In(1); In? b = new In(x); return a < b; }",
            Types
        );
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void AnOperatorThatThrowsThrows()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var r = new R(x); r -= 1; return r.V; }", Types);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [int.MinValue]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [TestCase("int Target(int x) { var w = new Widened(x); w -= 1; return w.V; }")]
    [TestCase("int Target(In[] values) => values[0] == new In(1) ? 1 : 0;")]
    public void AnotherOperatorShapeStaysUnsupported(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void AnOperatorThatMayDeclareAPreconditionStaysUnsupported()
    {
        using var subject = TypedProgramSubject.Create("int Target(R r) { r += r; return r.V; }", Types);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static context => context.Target.MethodKind != Microsoft.CodeAnalysis.MethodKind.UserDefinedOperator,
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("object Target(System.TimeSpan a, System.TimeSpan b) { a += b; return a; }")]
    [TestCase("object Target(System.DateTime a, System.TimeSpan b) { a -= b; return a; }")]
    [TestCase("object Target(System.Numerics.BigInteger a) { var t = a; t *= a; return t; }")]
    [TestCase("object Target(System.Numerics.Vector2 a, float f) { a *= f; return a; }")]
    public void AMetadataOperatorIsOneUnknownCall(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var operators = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .Count(static name => name.Contains("op_", StringComparison.Ordinal));

        Assert.That(operators, Is.EqualTo(1));
    }

    [Test]
    public void WithoutOpaqueCallsAMetadataOperatorStaysUnsupported()
    {
        using var subject = TypedProgramSubject.Create("object Target(System.TimeSpan a) { a += a; return a; }");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
