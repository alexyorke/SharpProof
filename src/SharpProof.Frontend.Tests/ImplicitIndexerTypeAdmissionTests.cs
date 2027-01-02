using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ImplicitIndexerTypeAdmissionTests
{
    private const string Declarations = """
        public class Bag
        {
            public int Length => 3;
            public int this[int i] { get => i; set { } }
            public Bag Slice(int start, int length) => this;
        }
        public class BagJ
        {
            public int Length => 3;
            public int[][] this[int i] { get => null; set { } }
        }
        public class BagD
        {
            public int Length => 3;
            public dynamic this[int i] { get => i; set { } }
        }
        public struct MutS
        {
            public int Length => 3;
            public int this[int i] { get => i; set { } }
        }
        public readonly struct RoS
        {
            public int Length => 3;
            public int this[int i] => i;
        }
        public class Item
        {
            public static Item operator +(Item a, Item b) => a;
        }
        """;

    // The result admission is the general opaque-call rule
    // (IsAdmittedReferenceReturnType), so jagged-array and dynamic indexer
    // results lower through the same opaque calls as ordinary calls instead
    // of abstaining on the narrower IsValueDomain check.
    [Test] public void JaggedResultReadLowersExactly() => AssertExact("int[][] Target(BagJ b) => b[^1];");
    [Test] public void JaggedResultStoreLowersExactly() => AssertExact("void Target(BagJ b) { b[^1] = null; }");
    [Test] public void DynamicResultReadLowersExactly() => AssertExact("object Target(BagD b) => b[^1];");
    [Test] public void DynamicResultStoreLowersExactly() => AssertExact("void Target(BagD b) { b[^1] = 1; }");

    [Test] public void CustomFromEndReadStillLowersExactly() => AssertExact("int Target(Bag b) => b[^1];");
    [Test] public void CustomRangeStillLowersExactly() => AssertExact("int Target(Bag b) => b[0..1].Length;");
    [Test] public void SpanFromEndReadStillLowersExactly() => AssertExact("int Target(System.Span<int> s) => s[^1];");
    [Test] public void StringBuilderFromEndReadStillLowersExactly() =>
        AssertExact("char Target(System.Text.StringBuilder sb) => sb[^1];");
    [Test] public void ReadonlyStructFromEndReadStillLowersExactly() => AssertExact("int Target(RoS s) => s[^1];");
    [Test] public void AnonymousObjectStillLowersExactly() =>
        AssertExact("int Target(int x) { var o = new { A = x }; return o.A; }");

    // Retained boundaries: a mutable struct receiver may be mutated by the
    // Length/indexer members (copied-receiver write-back is not modeled),
    // and reference-element compound updates are rejected downstream.
    [Test] public void MutableStructFromEndReadStillAbstains() => AssertNotExact("int Target(MutS s) => s[^1];");
    [Test] public void ClassElementCompoundStillAbstains() =>
        AssertNotExact("void Target(Item[] a, Item x) { a[^1] += x; }");

    private static void AssertExact(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var subject = LoweringOnlySubject.Create(member, Declarations);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static void AssertNotExact(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var subject = LoweringOnlySubject.Create(member, Declarations);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
    }
}
