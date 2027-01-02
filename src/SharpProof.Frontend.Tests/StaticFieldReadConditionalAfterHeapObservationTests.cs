using NUnit.Framework;

namespace SharpProof.Frontend.Test;

/// <summary>
/// A beforefieldinit static read in one arm of a conditional that follows
/// a heap observation (ECMA-335, 6th edition, Part I section 8.9.5: the
/// initializer runs at, or sometime before, the first static-field access
/// on each path). The deferred-initialization plan is admitted only when
/// the completion cannot leak onto another path: an entry-input condition
/// apart from non-call single observations (which join the observation
/// set, since the condition runs before either arm), exactly one
/// candidate arm, no other access to the candidate owner in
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
    // shapes flip to exact, including (genH) a heap observation inside the
    // condition and decision chains (&&/|| conditions and nested
    // conditionals) whose single candidate leaf is reached along one
    // decision path. Both-arm, other-owner, and later-read shapes stay
    // refused,
    // as do calls outside the candidate arm, whose lowering could consult
    // the initialized-owner state on a path where the initializer did not run.
    [TestCase("P0-straight", "int Target(Box b) { var v = b.Value; return D.P + v; }", true)]
    [TestCase("P1-single-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : 0; }", true)]
    [TestCase("P2-both-arms-same-owner", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : D.Q; }", false)]
    [TestCase("P3-both-arms-same-prop", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : D.P; }", false)]
    [TestCase("P4-other-type", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : E.P; }", false)]
    [TestCase("P5-single-arm-false", "int Target(Box b) { var v = b.Value; return v > 0 ? 0 : D.P; }", true)]
    [TestCase("P6-no-heap-entry-cond", "int Target(int n) { return n > 0 ? D.P : 0; }", true)]
    [TestCase("P7-heap-in-condition", "int Target(Box b) { return b.Value > 0 ? D.P : 0; }", true)]
    [TestCase("P8-single-arm-then-later-read", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x + D.P; }", false)]
    [TestCase("P9-field-single-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.F : 0; }", true)]
    [TestCase("P10-field-both-arms", "int Target(Box b) { var v = b.Value; return v > 0 ? D.F : D.F; }", false)]
    [TestCase("P11-binary-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P + 1 : 0; }", true)]
    [TestCase("P12-assign-return-x", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x; }", true)]
    [TestCase("P13-heap-other-arm", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : b.Value; }", true)]
    [TestCase("P14-and-condition", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 ? D.P : 0; }", true)]
    [TestCase("P15-nested-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 ? (n > 0 ? D.P : 0) : 0; }", true)]
    [TestCase("P16-later-other-owner", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return x + E.P; }", false)]
    [TestCase("P17-stmt-form", "int Target(Box b) { var v = b.Value; int x; if (v > 0) { x = D.P; } else { x = 0; } return x; }", true)]
    [TestCase("P18-other-arm-call", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : Aux.Foo(v); }", false)]
    [TestCase("P19-postjoin-call", "int Target(Box b) { var v = b.Value; var x = v > 0 ? D.P : 0; return Aux.Foo(x); }", false)]
    [TestCase("P20-candidate-arm-call-after", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P + Aux.Foo(v) : 0; }", true)]
    // The other arm's heap read precedes the other owner's read, so that
    // read has no guarded initializer and the method abstains overall.
    [TestCase("P21-other-arm-heap-then-other", "int Target(Box b) { var v = b.Value; return v > 0 ? D.P : b.Value + E.P; }", false)]
    [TestCase("P22-candidate-as-call-arg", "int Target(Box b) { var v = b.Value; return v > 0 ? Aux.Foo(D.P) : 0; }", true)]
    // Heap observation inside the condition itself (genH widening): the
    // condition block is evaluated before either arm on every path, so its
    // non-call observations join the deferred observation set under the
    // same guards as a prefix observation. Short-circuit conditions,
    // both-arm reads, later same-owner reads, other-arm calls, and calls
    // in the condition stay refused. A conditional reached as the
    // first-observed (leftmost) operand of a binary head is admitted
    // under the same guards; a call after that join stays refused.
    [TestCase("P23-prefix-and-heap-condition", "int Target(Box b) { var v = b.Value; return b.Value > 0 ? D.P : 0; }", true)]
    [TestCase("P24-heap-condition-false-arm", "int Target(Box b) { return b.Value > 0 ? 0 : D.P; }", true)]
    [TestCase("P25-heap-condition-both-arms", "int Target(Box b) { return b.Value > 0 ? D.P : D.Q; }", false)]
    [TestCase("P26-heap-condition-two-heap-reads", "int Target(Box b, Box c) { return b.Value + c.Value > 0 ? D.P : 0; }", true)]
    // Already exact before the genH widening (guarded-initialization route,
    // not this planner); the widening must not change it.
    [TestCase("P27-heap-condition-short-circuit", "int Target(Box b, int n) { return n > 0 && b.Value > 0 ? D.P : 0; }", true)]
    [TestCase("P28-heap-condition-then-later-read", "int Target(Box b) { var x = b.Value > 0 ? D.P : 0; return x + D.P; }", false)]
    [TestCase("P29-heap-condition-other-arm-call", "int Target(Box b) { return b.Value > 0 ? D.P : Aux.Foo(1); }", false)]
    [TestCase("P30-heap-condition-field", "int Target(Box b) { return b.Value > 0 ? D.F : 0; }", true)]
    [TestCase("P31-call-in-heap-condition", "int Target(Box b) { var v = b.Value; return Aux.Foo(v) > 0 ? D.P : 0; }", false)]
    [TestCase("P32-heap-condition-stmt-form", "int Target(Box b) { int x; if (b.Value > 0) { x = D.P; } else { x = 0; } return x; }", true)]
    [TestCase("P33-heap-condition-binary-head", "int Target(Box b) { return (b.Value > 0 ? D.P : 0) + 1; }", true)]
    [TestCase("P34-binary-head-call-after-join", "int Target(Box b) { return (b.Value > 0 ? D.P : 0) + Aux.Foo(1); }", false)]
    // Right-operand conditional is already exact before genH (guarded route).
    [TestCase("P35-binary-head-right-conditional", "int Target(Box b) { return 1 + (b.Value > 0 ? D.P : 0); }", true)]
    // Decision chains: &&/|| decompose into further condition blocks and
    // nested conditionals into nested decision blocks; the planner walks
    // the single candidate path, collecting condition observations along
    // it. A shared exit arm reached from several chain blocks is the same
    // read operation on every such path and counts once.
    [TestCase("P36-and-false-shared-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 ? 0 : D.P; }", true)]
    [TestCase("P37-or-true-shared-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 || n > 0 ? D.P : 0; }", true)]
    [TestCase("P38-or-false-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 || n > 0 ? 0 : D.P; }", true)]
    [TestCase("P39-nested-false-arm", "int Target(Box b, int n) { var v = b.Value; return v > 0 ? 0 : (n > 0 ? D.P : 0); }", true)]
    [TestCase("P40-and-heap-second-condition", "int Target(Box b) { var v = b.Value; return v > 0 && b.Value > 0 ? D.P : 0; }", true)]
    [TestCase("P41-triple-and", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 && n < 10 ? D.P : 0; }", true)]
    [TestCase("P42-and-stmt-true-arm", "int Target(Box b, int n) { var v = b.Value; int x; if (v > 0 && n > 0) { x = D.P; } else { x = 0; } return x; }", true)]
    [TestCase("P43-and-stmt-false-arm", "int Target(Box b, int n) { var v = b.Value; int x; if (v > 0 && n > 0) { x = 0; } else { x = D.P; } return x; }", true)]
    [TestCase("P44-and-both-arms", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 ? D.P : D.Q; }", false)]
    [TestCase("P45-and-call-in-second-condition", "int Target(Box b, int n) { var v = b.Value; return v > 0 && Aux.Foo(v) > 0 ? D.P : 0; }", false)]
    [TestCase("P46-and-other-arm-call", "int Target(Box b, int n) { var v = b.Value; return v > 0 && n > 0 ? D.P : Aux.Foo(v); }", false)]
    [TestCase("P47-nested-outer-other-owner", "int Target(Box b, int n) { var v = b.Value; return v > 0 ? (n > 0 ? D.P : 0) : D.Q; }", false)]
    public void ConditionalStaticReadAfterHeapObservation(string label, string member, bool expectedExact)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(expectedExact),
            $"{label}: expected exact={expectedExact}, abstention={lowering.Classification.Abstention}");
    }

    // The arm's read initializes K on that path only. An operator or
    // conversion of K after the join reads K's storage on both paths, so it
    // must not be lowered as if the initializer had always run.
    [TestCase("int Target(Box b, K k) { var v = b.Value; var x = v > 0 ? K.F : 0; return k + x; }")]
    [TestCase("int Target(Box b, K k) { var v = b.Value; var x = v > 0 ? 0 : K.F; return k + x; }")]
    [TestCase("int Target(Box b, K k) { var x = b.Value > 0 ? K.F : 0; return x + (int)k; }")]
    [TestCase("int Target(Box b, K k) { var v = b.Value; return v > 0 ? K.F : k; }")]
    [TestCase("int Target(Box b, K k) { var v = b.Value; return v > 0 ? 0 : k; }")]
    public void OwnerOperatorsOutsideTheArmDoNotInheritItsInitialization(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string owner = """
            public sealed class K
            {
                public static readonly int F = Create();
                private static int Create() { System.Console.WriteLine(); return 5; }
                public static implicit operator int(K k) => F;
                public static int operator +(K k, int n) { return F + n; }
            }
            """;
        using var subject = TypedProgramSubject.Create(member, Types + owner, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.False);
    }
}
