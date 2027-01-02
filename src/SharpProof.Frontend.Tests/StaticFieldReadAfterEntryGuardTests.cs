using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A pure entry-guard clause (null/range check returning an entry value or
// throwing a core exception) cannot observe a beforefieldinit initializer.
// Advancing PlanFieldInitialization past such guards, and running it in
// LowerRegions for methods with throw clauses, lowers static field and
// property reads after subsequent heap observations while preserving the
// optional may-run-before and mandatory initialization boundaries.
[TestFixture]
public sealed class StaticFieldReadAfterEntryGuardTests
{
    private const string Types = """
        public sealed class Box { public int Value; }
        public sealed class CustomException : System.Exception
        {
            public CustomException(int code) { }
        }
        public static class Side
        {
            public static int Hits;
            public static void Touch() { Hits++; }
        }
        public static class D
        {
            public static int P { get; } = Create();
            public static readonly int F = Create();
            private static int Create() { System.Console.WriteLine(); return 5; }
        }
        public static class E
        {
            public static readonly int F = Create();
            private static int Create() { System.Console.WriteLine(); return 7; }
        }
        """;

    [TestCase("guard-return-field", "int Target(Box? b) { if (b == null) return 0; var v = b.Value; return v + D.F; }")]
    [TestCase("guard-return-prop", "int Target(Box? b) { if (b == null) return 0; var v = b.Value; return v + D.P; }")]
    [TestCase("guard-flag-field", "int Target(bool flag, Box b) { if (flag) return 0; var v = b.Value; return v + D.F; }")]
    [TestCase("guard-throw-field", "int Target(Box? b) { if (b == null) throw new System.ArgumentNullException(nameof(b)); var v = b.Value; return v + D.F; }")]
    [TestCase("guard-throw-prop", "int Target(Box? b) { if (b == null) throw new System.ArgumentNullException(nameof(b)); var v = b.Value; return v + D.P; }")]
    [TestCase("heap-then-throw-field", "int Target(Box b) { var v = b.Value; if (v < 0) throw new System.ArgumentException(); return v + D.F; }")]
    [TestCase("heap-then-throw-prop", "int Target(Box b) { var v = b.Value; if (v < 0) throw new System.ArgumentException(); return v + D.P; }")]
    [TestCase("chained-guards-field", "int Target(bool flag, Box? b) { if (flag) return -1; if (b == null) throw new System.ArgumentNullException(nameof(b)); var v = b.Value; return v + D.F; }")]
    [TestCase("guard-throw-then-cond-prop", "int Target(Box? b) { if (b == null) throw new System.ArgumentNullException(nameof(b)); var v = b.Value; return v > 0 ? D.P : 0; }")]
    public void StaticReadsAfterPureEntryGuardsKeepInitializerEffects(string label, string member)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True,
            $"{label}: Abstention={lowering.Classification.Abstention}");
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True, label);
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False, label);
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty, label);
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True, label);
    }

    [TestCase("guard-return-reads-owner", "int Target(Box? b) { if (b == null) return D.F; var v = b.Value; return v + D.F; }")]
    [TestCase("guard-throw-custom-reads-owner", "int Target(Box? b) { if (b == null) throw new CustomException(D.F); var v = b.Value; return v + D.F; }")]
    [TestCase("guard-return-has-side-effect", "int Target(Box? b) { if (b == null) { Side.Touch(); return 0; } var v = b.Value; return v + D.F; }")]
    [TestCase("guard-throw-then-later-same-owner", "int Target(Box? b) { if (b == null) throw new System.ArgumentNullException(nameof(b)); var v = b.Value; var x = v > 0 ? D.P : 0; return x + D.P; }")]
    [TestCase("guard-return-then-two-owners", "int Target(Box? b) { if (b == null) return 0; var v = b.Value; return v + D.F + E.F; }")]
    [TestCase("try-catch-field-stays-rejected", "int Target() { try { return D.F; } catch { return 0; } }")]
    public void UnsafeOrImpureEntryGuardsStayRejected(string label, string member)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False, $"{label}: expected rejection");
    }
}
