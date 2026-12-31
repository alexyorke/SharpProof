using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Tranche 2 (family C3): async analog of ref/out helper writes to captured
// modeled-struct cells. A synchronous source helper taking the cell by
// ref/out updates the same tracked cell on either side of an await; the
// owner forgets the cell at escape/call boundaries. Structs with mutable
// reference fields and framework out targets (a leaf field) stay refused,
// matching the synchronous shapes.
[TestFixture]
public sealed class AsyncRefHelperCapturedStructLoweringTests
{
    private const string Types = """
        public struct Managed { public int Value; public string Text; }
        public struct ArrayHolder { public int Value; public int[] Data; }
        public struct ObjectHolder { public int Value; public object O; }
        public static class RefHelpers {
        public static void Bump(ref Managed m) { m.Value++; }
        public static void Bump2(ref Managed m, ref int other) { m.Value++; other++; }
        public static void Init(out Managed m) { m = new Managed(); }
        public static void BumpInt(ref int x) { x++; }
        public static void BumpArray(ref ArrayHolder m) { m.Value++; }
        public static void BumpObject(ref ObjectHolder m) { m.Value++; }
        }
        """;

    private static void AssertLowers(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }", Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static void AssertRefused(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }", Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("Managed m = default; System.Func<int> f = () => { RefHelpers.Bump(ref m); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "sync control")]
    [TestCase("Managed m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.Bump(ref m); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "ref whole cell after await")]
    [TestCase("Managed m = default; int other = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.Bump2(ref m, ref other); return m.Value + other; }; System.GC.KeepAlive(f); return m.Value + other;", "distinct cells after await")]
    [TestCase("Managed m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.Init(out m); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "out whole cell after await")]
    [TestCase("Managed m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { RefHelpers.Bump(ref m); await System.Threading.Tasks.Task.Yield(); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "ref whole cell before await")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.BumpInt(ref x); return x; }; System.GC.KeepAlive(f); return x;", "scalar ref after await")]
    public void AsyncRefHelperWritesToCapturedCellsLower(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertLowers(body);
    }

    [Test]
    public void AnAwaitedAsyncRefHelperWriteLowersInItsOwner()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int n) { Managed m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.Bump(ref m); return m.Value; }; int r = await f(); return m.Value * 10 + r; }",
            Types,
            admitsAsync: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("ArrayHolder m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.BumpArray(ref m); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "array-field struct")]
    [TestCase("ObjectHolder m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); RefHelpers.BumpObject(ref m); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "object-field struct")]
    [TestCase("Managed m = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); int.TryParse(\"1\", out m.Value); return m.Value; }; System.GC.KeepAlive(f); return m.Value;", "framework out leaf")]
    public void AsyncRefHelperWritesOutsideTheRuleStayRefused(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertRefused(body);
    }
}
