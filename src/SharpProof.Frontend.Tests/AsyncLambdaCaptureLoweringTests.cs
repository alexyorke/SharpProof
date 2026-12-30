using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Slice C3 (UnsupportedOperationKind: AnonymousFunction, sole 5,418): an async
// lambda that directly writes a captured variable (scalar local/parameter,
// modeled-struct cell, or tuple/coalesce target) on either side of an await.
// Pre-fix every variant below abstained with UnsupportedOperationKind at the
// delegate creation because direct writes inside async lambdas were not
// classified as lambda writes, so the captured cell had to stay unread after
// exposure. Post-fix they classify like synchronous lambda writes and the
// owner forgets the cell at the usual escape/call boundaries.
[TestFixture]
public sealed class AsyncLambdaCaptureLoweringTests
{
    private const string Types = """
        public struct Counter { public int Value; public int Bump() => ++Value; }
        public static class SinkHost { public static void Sink(System.Delegate d) { } }
        """;

    private static FrontendProgramLoweringResult Lower(string body, out TypedProgramSubject subject)
    {
        subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }", Types);
        return subject.LowerSourceCalls(false, opaqueCalls: true);
    }

    private static void AssertLowers(string body)
    {
        var lowered = Lower(body, out var subject);
        using (subject)
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        }
    }

    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; System.GC.KeepAlive(f); return x;", "post-await increment")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); x = 1; return x; }; System.GC.KeepAlive(f); return x;", "post-await assignment")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); x += 2; return x; }; System.GC.KeepAlive(f); return x;", "post-await compound")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { x++; await System.Threading.Tasks.Task.Yield(); return x; }; System.GC.KeepAlive(f); return x;", "pre-await write")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { x++; return x; }; System.GC.KeepAlive(f); return x;", "async without await")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task> f = async () => { for (int i = 0; i < 2; i++) { await System.Threading.Tasks.Task.Yield(); x++; } }; System.GC.KeepAlive(f); return x;", "loop across awaits")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return System.Threading.Interlocked.Increment(ref x); }; System.GC.KeepAlive(f); return x;", "interlocked after await")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return ++x; }; System.GC.KeepAlive(f); return x;", "pre-increment after await")]
    [TestCase("System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return ++n; }; System.GC.KeepAlive(f); return n;", "captured parameter")]
    [TestCase("int x = n; int y = 0; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); x++; y += 2; return x + y; }; System.GC.KeepAlive(f); return x + y;", "two captures")]
    [TestCase("int x = n; System.Func<int> g = () => x; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; System.GC.KeepAlive(g); System.GC.KeepAlive(f); return x;", "shared with sync lambda")]
    [TestCase("int x = n; int y = 0; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); (x, y) = (1, 2); return x; }; System.GC.KeepAlive(f); return x + y;", "tuple write after await")]
    [TestCase("int? x = null; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); x ??= 7; return x ?? 0; }; System.GC.KeepAlive(f); return x ?? 0;", "coalesce write after await")]
    [TestCase("Counter c = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return c.Value++; }; System.GC.KeepAlive(f); return c.Value;", "struct field after await")]
    [TestCase("Counter c = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return c.Bump(); }; System.GC.KeepAlive(f); return c.Value;", "struct method after await")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); System.Func<int> g = () => ++x; return g(); }; System.GC.KeepAlive(f); return x;", "sync lambda nested in async lambda")]
    [TestCase("int x = n; SinkHost.Sink((System.Func<System.Threading.Tasks.Task>)(async () => { await System.Threading.Tasks.Task.Yield(); x++; })); return x;", "sink escape")]
    public void AsyncLambdaDirectCapturedWritesLower(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertLowers(body);
    }

    [Test]
    public void AnAwaitedAsyncLambdaWriteLowersInItsOwner()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int n) { int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; int r = await f(); return x * 10 + r; }",
            Types,
            admitsAsync: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void AnEscapedAsyncLambdaWriteForgetsTheCapturedCell()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n, System.Action<System.Func<System.Threading.Tasks.Task>> sink) { int x = n; sink(async () => { await System.Threading.Tasks.Task.Yield(); x++; }); return x; }",
            Types
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            var cell = subject.Context.Variables.Single(binding => binding.Symbol.Name == "x").Variable;
            var forgotten = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == cell && assign.Value is IrVariableTerm { Variable: var source }
                    && subject.Factory.GetString(subject.Factory.GetVariableInfo(source).Name)
                        .StartsWith("reference-alias:", StringComparison.Ordinal));
            Assert.That(forgotten, Is.True);
        }
    }

    [Test]
    public void ASynchronousLambdaWriteStillLowers()
    {
        AssertLowers("int x = n; System.Func<int> f = () => x++; System.GC.KeepAlive(f); return x;");
    }

    [Test]
    public void AStringAssignmentInAnAsyncLambdaStaysRefusedLikeTheSynchronousShape()
    {
        // Writing a captured string cell in a lambda (sync or async) is refused
        // while the owner still reads it afterwards; see the synchronous case
        // in CapturedStorageLoweringTests.
        var lowered = Lower(
            "string s = n.ToString(); System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); s = \"changed\"; return s.Length; }; System.GC.KeepAlive(f); return s.Length;",
            out var subject
        );
        using (subject)
        {
            Assert.That(lowered.IsExact, Is.False);
        }
    }
}
