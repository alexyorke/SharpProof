using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Regression for the corpus label
// "UnsupportedOperationKind: field source class static" (7,598 sole methods
// at base d9529eb81), B2 slice: a beforefieldinit static field read whose
// straight-line prefix contains a call that is not a single observation
// (a source or instance call, a call on the declaring type, a metadata call
// over a heap element, or a call in the same expression).
// Every case below failed on the base with abstention
// UnsupportedOperationKind at the field read; reads after calls are already
// covered for metadata calls over entry inputs and for explicit-constructor
// declaring types, which intentionally stay out of this file.
[TestFixture]
public sealed class StaticFieldReadAfterCallLoweringTests
{
    private const string Types = """
        public static class Bfi
        {
            public static readonly int Value = Create();
            private static int Create() { System.Console.WriteLine(); return 1; }
            public static void Touch() { System.Console.WriteLine(); }
        }
        public static class Helper
        {
            public static void Touch() { System.Console.WriteLine(); }
            public static int Get(int n) { System.Console.WriteLine(n); return n; }
        }
        public sealed class Box
        {
            public int Number;
            public void Touch() { System.Console.WriteLine(); }
            public int Get() { return Number; }
        }
        public static class Consume { public static int Id(int x) => x; }
        """;

    [TestCase("int Target() { Helper.Touch(); return Bfi.Value; }")]
    [TestCase("int Target(Box box) { box.Touch(); return Bfi.Value; }")]
    [TestCase("int Target(int n) { int x = Helper.Get(n); return x + Bfi.Value; }")]
    [TestCase("int Target(Box box) { int x = box.Get(); return x + Bfi.Value; }")]
    [TestCase("int Target() { return Helper.Get(1) + Bfi.Value; }")]
    [TestCase("int Target() { Bfi.Touch(); return Bfi.Value; }")]
    [TestCase("int Target(int[] a) { System.Console.WriteLine(a[0]); return Bfi.Value; }")]
    [TestCase("int Target(Box box) { var t = box.ToString(); return Bfi.Value; }")]
    [TestCase("int Target() { Helper.Touch(); return Consume.Id(Bfi.Value); }")]
    [TestCase("int Target(System.Text.StringBuilder sb) { sb.Append(\"x\"); return Bfi.Value; }")]
    [TestCase("int Target() { Helper.Touch(); System.Console.WriteLine(); return Bfi.Value; }")]
    [TestCase("int Target(int n) { n.ToString(); return Bfi.Value; }")]
    public void StaticFieldReadsAfterCallsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
