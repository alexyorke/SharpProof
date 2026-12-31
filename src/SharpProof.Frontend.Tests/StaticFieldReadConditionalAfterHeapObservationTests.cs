using NUnit.Framework;

namespace SharpProof.Frontend.Test;

/// <summary>
/// A beforefieldinit static read in one arm of a conditional that follows
/// a heap observation (ECMA-335, 6th edition, Part I section 8.9.5: the
/// initializer runs at, or sometime before, the first static-field access
/// on each path). The deferred-initialization plan is admitted only when
/// the completion cannot leak onto another path: a pure entry condition,
/// exactly one candidate arm, no other access to the candidate owner in
/// the body, and no call, creation, or anonymous function outside the
/// prefix chain and the candidate arm.
/// </summary>
[TestFixture]
public sealed class StaticFieldReadConditionalAfterHeapObservationTests
{
    private const string Types = """
        public sealed class Box { public int Value; }
        public static class D
        {
            public static int P { get; } = Create();
            public static int Q { get; } = Create() + 1;
            public static readonly int F = Create();
            private static int Create() { System.Console.WriteLine(); return 5; }
        }
        public static class E
        {
            public static int P { get; } = Create();
            private static int Create() { System.Console.WriteLine(); return 7; }
        }
        public static class Aux
        {
            public static int Foo(int n) { return n + D.P; }
        }
        """;

    // Straight-line and no-heap shapes were already exact; the single-arm
    // shapes flip to exact. Both-arm, other-owner, heap-condition,
    // nested, short-circuit-condition, and later-read shapes stay refused,
    // as do calls outside the candidate arm, whose lowering could consult
    // the initialized-owner state on a path where the initializer did not run.
    [TestCase("P0-straight", "int Target(Box b) { var v = b.Value; return D.P + v; }", true)]
    [TestCase("P1-single-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : 0; }", true)]
    [TestCase("P2-both-arms-same-owner", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : D.Q; }", false)]
    [TestCase("P3-both-arms-same-prop", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : D.P; }", false)]
    [TestCase("P4-other-type", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : E.P; }", false)]
    [TestCase("P5-single-arm-false", "int Target(Box b) { var v = b.Value; return v > 0 ? 0 : D.P; }", true)]
    [TestCase("P6-no-heap-entry-cond", "int Target(int n) { return n > 0 ? D.P : 0; }", true)]
    [TestCase("P7-heap-in-condition", "int Target(Box b) { return b.Value > 0 ? D.P : 0; }", false)]
    [TestCase("P8-single-arm-then-later-read", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x + D.P; }", false)]
    [TestCase("P9-field-single-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.F : 0; }", true)]
    [TestCase("P10-field-both-arms", "int Target(Box b) { var v = b.Value; return v > 0 ? D.F : D.F; }", false)]
    [TestCase("P11-binary-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P + 1 : 0; }", true)]
    [TestCase("P12-assign-return-x", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x; }", true)]
    [TestCase("P13-heap-other-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : b.Value; }", true)]
    [TestCase("P14-and-condition", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 ? D.P : 0; }", false)]
    [TestCase("P15-nested-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 ? (n > 0 ? D.P : 0) : 0; }", false)]
    [TestCase("P16-later-other-owner", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x + E.P; }", false)]
    [TestCase("P17-stmt-form", "int Target(Box b) { var v = b.Value; int x; if (v > 0) { x = D.P; } else { x = 0; } return x; }", true)]
    [TestCase("P18-other-arm-call", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : Aux.Foo(v); }", false)]
    [TestCase("P19-postjoin-call", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return Aux.Foo(x); }", false)]
    [TestCase("P20-candidate-arm-call-after", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P + Aux.Foo(v) : 0; }", true)]
    // The other arm's heap read precedes the other owner's read, so that
    // read has no guarded initializer and the method abstains overall.
    [TestCase("P21-other-arm-heap-then-other", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : b.Value + E.P; }", false)]
    [TestCase("P22-candidate-as-call-arg", "int Target(Box b) { var v = b.Value; return v > 0 ? Aux.Foo(D.P) : 0; }", true)]
    public void ConditionalStaticReadAfterHeapObservation(string label, string member, bool expectedExact)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(expectedExact),
            $"{label}: expected exact={expectedExact}, abstention={lowering.Classification.Abstention}");
    }
}
