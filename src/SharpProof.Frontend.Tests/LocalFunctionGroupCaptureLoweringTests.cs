using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Tranche 2 (family C3, UnsupportedOperationKind: AnonymousFunction sole
// 5,418): a local function converted to a delegate (method group) that
// directly writes a captured scalar, modeled-struct, or reference cell, on
// either side of an await/yield — sync and async iterators included. The
// owner tracks the cell and forgets it at escape/call boundaries, exactly
// as for a lambda body write. String captures written by the local
// function and writes from a nested local function stay refused.
[TestFixture]
public sealed class LocalFunctionGroupCaptureLoweringTests
{
    private static void AssertLowers(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static void AssertRefused(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("int x = n; int Inner() { x++; return x; } System.Func<int> f = Inner; System.GC.KeepAlive(f); return x;", "sync local function")]
    [TestCase("int x = n; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); x++; return x; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return x;", "async local function after await")]
    [TestCase("int x = n; System.Collections.Generic.IEnumerable<int> Inner() { yield return x; x++; yield return x; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "sync iterator")]
    [TestCase("int x = n; async System.Collections.Generic.IAsyncEnumerable<int> Inner() { yield return x; x++; await System.Threading.Tasks.Task.Yield(); yield return x; } System.Func<System.Collections.Generic.IAsyncEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "async iterator")]
    [TestCase("async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); return ++n; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return n;", "captured parameter")]
    [TestCase("int x = n; int y = 0; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); (x, y) = (1, 2); return x; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return x + y;", "tuple write")]
    [TestCase("int? x = null; System.Collections.Generic.IEnumerable<int> Inner() { yield return x ?? 0; x ??= 7; yield return x ?? 0; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x ?? 0;", "coalesce in iterator")]
    [TestCase("object o = null; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); o = new object(); return 1; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return o == null ? 0 : 1;", "reference capture written after await")]
    public void WritingLocalFunctionGroupsLower(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertLowers(body);
    }

    [TestCase("string s = \"a\"; System.Collections.Generic.IEnumerable<int> Inner() { yield return s.Length; s = \"b\"; yield return s.Length; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return s.Length;", "string capture")]

    [TestCase("int x = n; System.Collections.Generic.IEnumerable<int> Inner() { void Bump() { x++; } yield return x; Bump(); yield return x; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "nested local function")]
    public void WritingLocalFunctionGroupsOutsideTheRuleStayRefused(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertRefused(body);
    }
}
