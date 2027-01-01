using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// The next value of `place op= value` depends on the operation and the old value, not on the place.
[TestFixture]
public sealed class PlaceUpdateLoweringTests
{
    private const string Types = """
        public readonly struct R
        {
            public readonly int V;
            public R(int v) { V = v; }
            public static R operator +(R a, R b) => new R(a.V * 10 + b.V);
        }
        public sealed class N
        {
            public int V;
            public static N operator +(N a, int b) { var n = new N(); n.V = a.V + b; return n; }
        }
        public struct Line { public R Total; public int Count; }
        public sealed class Box
        {
            public R Value;
            public N Node;
            public int Count;
            public int? Maybe;
            public bool? Flag;
            public string Text;
            public Box Next;
            public Line Line;
            public R Auto { get; set; }
            public int? AutoMaybe { get; set; }
            public Box() { Value = new R(1); Node = new N(); Text = ""; }
        }
        """;

    [TestCase("int Target(int x) { var b = new Box(); b.Value += new R(x); return b.Value.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); return (b.Value += (b.Value = new R(x))).V; }")]
    [TestCase("int Target(int x) { var b = new Box(); var c = b; b.Value += (b = new Box { Value = new R(7) }).Value; return c.Value.V * 100 + b.Value.V + x; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Next = new Box(); b.Next.Value += new R(x); return b.Next.Value.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Auto = new R(1); b.Auto += new R(x); return b.Auto.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); var old = b.Node; b.Node += x; return b.Node.V * 10 + old.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Line = new Line(); b.Line.Total = new R(1); b.Line.Total += new R(x); return b.Line.Total.V; }")]
    [TestCase("int Target(int x) { var l = new Line(); l.Total += new R(x); var c = l; c.Total += new R(3); return l.Total.V * 100 + c.Total.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Value += x > 0 ? new R(1) : new R(2); return b.Value.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); var c = b; b.Value += x > 0 ? (b = new Box()).Value : new R(2); return c.Value.V * 100 + b.Value.V; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Next = new Box(); ref R r = ref b.Next.Value; r += new R(x); return b.Next.Value.V; }")]
    public void AnUpdateReplaysAsCompiled(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var argument in new[] { -3, 0, 4 })
        {
            var replay = subject.Execute(lowered, [argument]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([argument])!)));
        }
    }

    // A nullable field has no modeled storage, so its value after a store is unknown and only the lowering can be checked.
    [TestCase("int Target(int x) { var b = new Box(); b.Maybe += x; return b.Maybe.HasValue ? 1 : 0; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Maybe = 2; b.Maybe += x; return b.Maybe.Value; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Maybe = 2; b.Maybe += (b.Maybe = 5) + x; return b.Maybe.Value; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Maybe = 2; int? none = null; b.Maybe *= none; return b.Maybe == null ? x : -1; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Flag |= x > 0; return b.Flag == true ? 1 : b.Flag == null ? 2 : 3; }")]
    [TestCase("int Target(int x) { var b = new Box(); b.Next = new Box(); b.Next.Line.Count = 1; var n = b.Next; ref int? r = ref b.Next.Maybe; b.Next = b; r = 1; r += x; return n.Maybe.Value; }")]
    [TestCase("int Target(int x) { F = x < 0 ? null : x; F += 1; return F ?? -1; } static int? F;")]
    [TestCase("int Target(int x) { F = x < 0 ? null : x; F++; return F ?? -1; } static int? F;")]
    public void AnUpdateOfANullableFieldLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("void Target(Entry e, System.TimeSpan t) { e.When += t; }")]
    [TestCase("void Target(Entry e, System.TimeSpan t, bool late) { e.When += late ? t : -t; }")]
    [TestCase("void Target(Entry e, System.TimeSpan t) { e.Due -= t; }")]
    [TestCase("void Target(System.TimeSpan t) { Entry.Total += t; }")]
    [TestCase("void Target(System.TimeSpan t) { Entry.AutoTotal += t; }")]
    [TestCase("void Target(System.Action a) { Entry.Handler += a; }")]
    [TestCase("void Target(int n) { Entry.Count += n; }")]
    [TestCase("string Target(Entry e, bool b) { e.Name += b ? \"x\" : \"y\"; return e.Name; }")]
    public void AnUpdateOfOpaqueStorageLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member, """
            public sealed class Entry
            {
                public System.DateTime When;
                public System.DateTime Due { get; set; }
                public string Name = "";
                public static System.TimeSpan Total;
                public static System.TimeSpan AutoTotal { get; set; }
                public static System.Action Handler;
                public static int? Count;
            }
            """);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(bool c) { int v = 1; ref int r = ref v; r += c ? (v = 5) : 0; return v; }")]
    [TestCase("int Target(bool c) { var a = new[] { 1 }; ref int r = ref a[0]; r += c ? (a[0] = 5) : 0; return a[0]; }")]
    [TestCase("int Target(bool c) { var b = new Box(); b.Next = new Box(); ref int r = ref b.Next.Count; r = 1; r += c ? (b.Next.Count = 5) : 0; return b.Next.Count; }")]
    public void AnUpdateThroughAReferenceReadsBeforeABranchingOperand(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var argument in new[] { false, true })
        {
            Assert.That(subject.Execute(lowered, [argument]).ReturnValue!.IntegerNumericValue,
                Is.EqualTo(new BigInteger((int)subject.Invoke([argument])!)));
        }
    }

    [Test]
    public void AVolatileUpdateStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("void Target(Entry e) { e.Count += 1; }", "public sealed class Entry { public volatile int Count; }");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
