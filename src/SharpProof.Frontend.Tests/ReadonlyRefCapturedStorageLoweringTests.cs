using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A readonly-ref (`in`) argument aliases its cell read-only: it cannot
// mutate the cell, retain a writable address, or observe a later lambda
// write through a heap field (ref fields exist only in ref structs, and
// `in` references cannot escape to a field at all). Capture admission
// therefore treats `in` like a by-value argument, exactly as MayChange
// already does for writes. Writable `ref`/`out` aliases keep their gates.
[TestFixture]
public sealed class ReadonlyRefCapturedStorageLoweringTests
{
    private const string Counter = " public struct Counter { public int Value; } ";

    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { var c = new Counter { Value = n }; sink(() => c.Value); Touch(in c); return c.Value; }"
            + " static void Touch(in Counter c) { }" + Counter
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { string text = \"ready\"; sink(() => text.Length); TouchS(in text); return text.Length; }"
            + " static void TouchS(in string s) { }"
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { string text = \"ready\"; TouchS(in text); sink(() => text.Length); return text.Length; }"
            + " static void TouchS(in string s) { }"
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { string text = n > 0 ? \"a\" : \"b\"; TouchS(in text); text = text + \"!\"; sink(() => text.Length); return n; }"
            + " static void TouchS(in string s) { }"
    )]
    [TestCase(
        "int Target(int n) { string text = \"ready\"; TouchS(in text); System.Func<int> f = () => text.Length; return text.Length; }"
            + " static void TouchS(in string s) { }"
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { var c = new Counter { Value = n }; sink(() => { Helper(ref c, in n); return c.Value; }); return c.Value; }"
            + " static void Helper(ref Counter c, in int k) { c.Value += k; }" + Counter
    )]
    public void ReadonlyRefArgumentsToCapturingOwnersLowerExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { var c = new Counter { Value = n }; sink(() => c.Value); Touch(ref c); return c.Value; }"
            + " static void Touch(ref Counter c) { }" + Counter
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { string text = \"ready\"; sink(() => text.Length); TouchR(ref text); return text.Length; }"
            + " static void TouchR(ref string s) { }"
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink, object o) { var c = new Counter { Value = n }; sink(() => c.Value); ((dynamic)o).M(ref c); return c.Value; }"
            + Counter
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { var c = new Counter { Value = n }; sink(() => { Helper(ref c, ref c); return c.Value; }); return c.Value; }"
            + " static void Helper(ref Counter a, ref Counter b) { a.Value++; }" + Counter
    )]
    [TestCase(
        "int Target(int n, System.Action<System.Func<int>> sink) { string text = \"ready\"; TouchS(in text); sink(() => { text = \"changed\"; return 0; }); return text.Length; }"
            + " static void TouchS(in string s) { }"
    )]
    public void WritableRefArgumentsAndUnreadWritesStillAbstain(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
