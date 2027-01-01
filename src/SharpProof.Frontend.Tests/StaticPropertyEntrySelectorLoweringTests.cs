using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StaticPropertyEntrySelectorLoweringTests
{
    private const string Types = """
        public static class Cache<T>
        {
            public static int Direct = System.Environment.TickCount;
            public static int Value { get; set; }
            public static int Computed { get { System.Console.WriteLine(); return Direct; } }
        }
        public static class Outer
        {
            public static class Inner
            {
                private static readonly int Seed = Create();
                private static int Create() { System.Console.WriteLine(); return 1; }
                public static int Value => Seed;
            }
        }
        public static class GenericOuter<T>
        {
            public static class Inner
            {
                private static readonly int Seed = Create();
                private static int Create() { System.Console.WriteLine(); return 1; }
                public static int Value => Seed;
            }
        }
        public readonly struct Pair
        {
            public Pair(bool flag, int count) { Flag = flag; Count = count; }
            public bool Flag { get; }
            public int Count { get; }
            public bool IsReady => Flag;
        }
        public struct FieldPair
        {
            public bool Flag;
            public InnerPair Inner;
        }
        public struct InnerPair
        {
            public bool Flag;
        }
        public class Holder
        {
            public bool Flag;
            public bool Evil { get { System.Console.WriteLine(); return true; } }
        }
        public struct EvilPair
        {
            public bool Evil { get { System.Console.WriteLine(); return true; } }
        }
        """;

    // Selectors read from values already held at entry: fields and pure
    // backing-field properties of by-value parameters, tuple elements,
    // nullable accessors, and array lengths. A beforefieldinit initializer
    // cannot reach a by-value copy, so keeping its effects on the selected
    // arm is sound, as with immutable string selectors (#1618).
    [TestCase("int Target(Pair p) => p.Flag ? Cache<int>.Value : 0;", TestName = "StructParameterAutoProperty")]
    [TestCase("int Target(FieldPair p) => p.Flag ? Cache<int>.Value : 0;", TestName = "StructParameterField")]
    [TestCase("int Target(Pair p) => p.IsReady ? Cache<int>.Value : 0;", TestName = "StructParameterComputedProperty")]
    [TestCase("int Target(Pair p) => p.Count == 1 ? Cache<int>.Value : 0;", TestName = "StructParameterCountComparison")]
    [TestCase("int Target(FieldPair p) => p.Inner.Flag ? Cache<int>.Value : 0;", TestName = "NestedStructField")]
    [TestCase("int Target((bool Flag, int Count) t) => t.Flag ? Cache<int>.Value : 0;", TestName = "TupleParameter")]
    [TestCase("int Target(int? n) => n.HasValue && n.Value == 1 ? Cache<int>.Value : 0;", TestName = "NullableValue")]
    [TestCase("int Target(int[] a) => a.Length == 1 ? Cache<int>.Value : 0;", TestName = "ArrayLength")]
    [TestCase("int Target(Pair p) { var q = p; return q.Flag ? Cache<int>.Value : 0; }", TestName = "LocalStructCopy")]
    [TestCase("int Target(Pair p) { switch (p.Count) { case 1: return Cache<int>.Value; default: return 0; } }", TestName = "SwitchOnStructCount")]
    [TestCase("int Target(int[] a) { switch (a.Length) { case 1: return Cache<int>.Computed; default: return 0; } }", TestName = "SwitchOnArrayLength")]
    [TestCase("int Target(Pair p) => p.Flag ? Outer.Inner.Value : 0;", TestName = "StructGuardNestedTarget")]
    [TestCase("int Target(int[] a) => a.Length == 1 ? GenericOuter<int>.Inner.Value : 0;", TestName = "ArrayLengthGuardGenericNestedTarget")]
    [TestCase("int Target(int? n) => (n).HasValue && (n).Value == 1 ? Cache<int>.Value : 0;", TestName = "NullableParenthesizedReceiver")]
    [TestCase("int Target(string s) => (s).Length == 1 ? Cache<int>.Value : 0;", TestName = "StringParenthesizedLength")]
    [TestCase("int Target(int x) => ((int?)x).HasValue && ((int?)x).Value == 1 ? Cache<int>.Value : 0;", TestName = "NullableConversionReceiver")]
    [TestCase("int Target(bool flag) => flag ? Cache<int>.Value : 0;", TestName = "BoolParameterControl")]
    public void EntryValueSelectorsKeepInitializerEffectsOnThePropertyPath(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("int Target(string left, string right) => left.Length == right.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(Pair p, int[] a) => p.Count < a.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(Pair p) => -p.Count > 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(Pair p) => ~p.Count == 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(Pair p, int[] a) => unchecked((uint)p.Count) < (uint)a.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(string left, string right) => -left.Length < -right.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(string text, int[] a) => unchecked((byte)text.Length) == a.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(FieldPair p, FieldPair q) { var copy = p; if (q.Flag) copy = q; return copy.Flag == p.Inner.Flag ? Cache<int>.Value : Cache<int>.Direct; }")]
    [TestCase("int Target(string text, string prefix) => text[text.Length - 1] == prefix[0] ? Cache<int>.Value : Cache<int>.Direct;")]
    public void ComposedSelectorsKeepBothInitializerBoundaries(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(calls.Select(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan!)
            .Select(span => subject.Source.Substring(span.Start, span.Length)), Is.EquivalentTo(new[] { "Cache<int>.Value", "Cache<int>.Direct" }));
    }

    [TestCase("int Target(Holder h, int[] a) => h.Flag && a.Length > 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(int[] a) => a[0] == a.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(EvilPair p, int[] a) => p.Evil == (a.Length > 0) ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(ref Pair p, int[] a) => p.Count < a.Length ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(ref Pair p) => ~p.Count == 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(int[] a) => -a[0] > 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(Pair p) => checked(-p.Count) > 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(int[] a) => 1 / a.Length > 0 ? Cache<int>.Value : Cache<int>.Direct;")]
    [TestCase("int Target(DynamicPair p) => -p.Value is null ? Cache<int>.Value : Cache<int>.Direct; public struct DynamicPair { public dynamic Value; }")]
    [TestCase("int Target(string text, bool flag, int[] values) { int n = 0; if (flag) n = values[0]; return n == text.Length ? Cache<int>.Value : Cache<int>.Direct; }")]
    public void ComposedSelectorsCannotTreatHeapReadsOrUserCodeAsEntryValues(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    // Heap receivers and user getters can observe initializer effects, so
    // they cannot be entry-value selectors on the guarded selector route
    // above (which pins the selector value from entry). As condition
    // observations of the deferred-initialization planner they are
    // admitted instead: the observation is consumed with the optional
    // may-run-before branch, so the initializer may havoc the receiver
    // before the read, exactly as for the straight-line prefix forms
    // (`var v = h.Flag; return v ? Cache<int>.Value : 0;`). The
    // initializer is therefore unchecked on the property path and its
    // effects are incomplete, matching the selector-route admissions.
    [TestCase("int Target(Holder h) => h.Flag ? Cache<int>.Value : 0;", TestName = "ClassReceiverField")]
    [TestCase("int Target(EvilPair p) => p.Evil ? Cache<int>.Value : 0;", TestName = "UserGetterOnStructParameter")]
    [TestCase("int Target(char[] text) => text[0] == 'a' ? Cache<int>.Value : 0;", TestName = "MutableArrayElement")]
    public void HeapConditionObservationsLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }
}
