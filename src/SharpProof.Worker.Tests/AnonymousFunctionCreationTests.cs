using System.Linq;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class AnonymousFunctionCreationTests
{
    private const string Types =
        "using SharpProof.Attributes;\n" + "public struct Counter { public int Value; public void Bump() { Value++; } }\n";

    private const string Statics = "static int s_count; static void Increment(ref int value) { value++; } ";

    [TestCase("[EnforcePure] public static System.Func<int,int> M() { return x => x + 1; }")]
    [TestCase("[DoesNotThrow] public static System.Func<int,int> M() { return x => x + 1; }")]
    [TestCase("[EnforcePure] public static System.Func<int,int> M(int k) { if (k < 0) { k = 0; } return x => x + k; }")]
    [TestCase("[DoesNotThrow] public static System.Func<int,int> M(int k) { if (k < 0) { k = 0; } return x => x + k; }")]
    [TestCase("[EnforcePure] public static System.Func<T,int> M<T>(System.Func<T,int> g) { return t => g(t) + 1; }")]
    [TestCase("[EnforcePure] public static System.Func<int,System.Func<int>> M() { return x => { int c = x * 2; return () => c; }; }")]
    [TestCase("[EnforcePure] public static System.Action M() { return () => { s_count++; }; }")]
    [TestCase("[DoesNotThrow] public static System.Action M() { return () => throw new System.InvalidOperationException(); }")]
    [TestCase("[EnforcePure] public static int M(int n) { System.Func<int> f = () => n; return n + 1; }")]
    [TestCase("[EnforcePure] public static System.Func<int> M(int n) { int x = n; x++; return () => x; }")]
    [TestCase("[EnforcePure] public static System.Action<int> M() { return delegate (int x) { s_count = x; }; }")]
    [TestCase("[EnforcePure] public static int M() { Counter c = default; System.Action a = () => c.Bump(); return c.Value; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Counter c = default; System.Action a = () => c.Value++; return c.Value; }")]
    public async Task CreatingADelegateRunsNoneOfTheBody(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public static class C { " + Statics + member + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public System.Func<int> M() { return () => field; }")]
    [TestCase("[DoesNotThrow] public System.Func<int> M() { return () => field + 1; }")]
    [TestCase("[EnforcePure] public System.Action M() { return () => { field = 2; }; }")]
    public async Task ReceiverCapturesAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public sealed class C { private int field; " + member + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public System.Func<int> M() => () => { value++; return value; };")]
    [TestCase("[DoesNotThrow] public System.Func<int> M() => () => value == 0 ? throw new System.Exception() : value;")]
    [TestCase("[EnforcePure] public System.Func<int> M(int local) => () => value + local;")]
    [TestCase(
        "[DoesNotThrow] public System.Func<System.Threading.Tasks.Task<int>> M() => async () => { await System.Threading.Tasks.Task.Yield(); return value; };"
    )]
    [TestCase("[EnforcePure] public System.Action M() => () => Bump(ref value); static void Bump(ref int item) { item++; }")]
    public async Task PrimaryConstructorCaptureDoesNotRunTheDeferredBody(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public sealed class C(int value) { " + member + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public int M() { System.Func<int> f = () => { value++; return value; }; return f(); }")]
    [TestCase(
        "[DoesNotThrow] public int M() { System.Func<int> f = () => value == 0 ? throw new System.Exception() : value; return f(); }"
    )]
    [TestCase("[ZeroAllocations] public System.Func<int> M() => () => value;")]
    [TestCase("[EnforcePure] public void M() { System.Action a = () => Bump(ref value); a(); } static void Bump(ref int item) { item++; }")]
    public async Task PrimaryConstructorCaptureDoesNotHideInvocationOrAllocation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public sealed class C(int value) { " + member + " }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task NameOfPrimaryParameterDoesNotMakeACachedLambdaDefinitelyAllocate()
    {
        var result = await ResultAsync(
            "public sealed class C(int value) { " + "[ZeroAllocations] public System.Func<string> M() => () => nameof(value); }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public System.Action M() => () => value.Bump();", true)]
    [TestCase("[EnforcePure] public void M() { System.Action action = () => value.Bump(); action(); }", false)]
    public async Task MutableStructCaptureRunsOnlyWhenTheDelegateIsInvoked(string member, bool proven)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public sealed class C(Counter value) { " + member + " }");

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvokingAPrimaryCaptureDoesNotPreserveAStaleFieldValue(bool invoke)
    {
        var call = invoke ? "System.Action action = () => { value++; field++; }; action(); " : "";
        var result = await ResultAsync(
            "public sealed class C(int value) { int field; "
                + "public int M() { Contract.Ensures(Contract.Result<int>() == 0); field = 0; "
                + call
                + "return field; } }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(!invoke), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static System.Func<int> M(int[] a) { a[0] = 1; return () => a.Length; }")]
    [TestCase("[EnforcePure] public static System.Func<int> M() { s_count = 1; return () => s_count; }")]
    [TestCase(
        "[DoesNotThrow] public static System.Func<int,int> M(int k) { if (k < 0) { throw new System.ArgumentOutOfRangeException(\"k\", \"negative\"); } return x => x + k; }"
    )]
    public async Task VisibleEffectsBesideALambdaAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public static class C { " + Statics + member + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); int x = n; System.Func<int> f = () => x; f(); return x; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n + 1); int x = n; System.Func<int> f = () => x; x = n + 1; f(); return x; }"
    )]
    public async Task ReadOnlyCapturesCanChangeAcrossUnknownCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public static class C { " + Statics + member + " }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int x = n; System.Action a = () => x++; a(); return x;")]
    [TestCase("int x = n; System.Action a = () => { x = 0; }; a(); return x;")]
    [TestCase("int x = n; System.Action a = () => Increment(ref x); a(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Action b = () => x--; f(); b(); return x;")]
    [TestCase("int x = n; void Bump() { x++; } System.Func<int> f = () => x; f(); return x;")]
    [TestCase("Counter c = default; c.Value = n; System.Action a = () => c.Bump(); a(); return c.Value;")]
    [TestCase("Counter c = default; c.Value = n; System.Action a = () => { c.Value++; }; a(); return c.Value;")]
    [TestCase("int x = n; System.Action a = () => { ref int r = ref x; r++; }; a(); return x;")]
    [TestCase("int x = n; int y = 0; System.Action a = () => { (x, y) = (y, x); }; a(); return x;")]
    [TestCase("object d = new object(); int x = n; System.Action a = () => ((dynamic)d).Bump(ref x); a(); return x;")]
    public async Task CapturedWritesStayUnknown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(
            "public static class C { "
                + Statics
                + "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); "
                + body
                + " } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("start.HasValue ? 1 : 0", false)]
    [TestCase("n", true)]
    public async Task AStoredCallbackCanUpdateACapturedNullable(string resultExpression, bool proven)
    {
        var result = await ResultAsync(
            "public sealed class Parser { System.Action<ulong> callback; "
                + "public Parser FullBox(System.Action<ulong> action) { callback = action; return this; } "
                + "public void Parse(byte[] data) => callback(data[0]); } "
                + "public static class C { public static int M(byte[] data, int n) { "
                + "Contract.Requires(n == 0); Contract.Ensures(Contract.Result<int>() == n); ulong? start = null; "
                + "new Parser().FullBox(value => { start ??= value; }).Parse(data); "
                + "return " + resultExpression + "; } }"
        );
        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AConstrainedReceiverCallbackPreservesIndependentScalarInputs()
    {
        var result = await ResultAsync(
            "public static class C { public static int M<T>(int n, T value, System.Collections.Generic.List<T> keys) "
                + "where T : System.IComparable<T> { Contract.Ensures(Contract.Result<int>() == n); "
                + "var index = keys.FindLastIndex(other => value.CompareTo(other) > 0); "
                + "keys.Insert(index + 1, value); return n; } }"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AnOpaqueCallbackPreservesTheScalarSnapshotOfACapturedField()
    {
        var result = await ResultAsync(
            "public static class C { public static int M(int n, System.Action<System.Action> hook) { "
                + "Contract.Ensures(Contract.Result<int>() == n); Counter c = default; c.Value = n; var before = c.Value; "
                + "hook(() => c.Value++); return before; } }"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("before", true)]
    [TestCase("counter.Value", false)]
    public async Task LocalFunctionRefHelperForgetsTheCellButPreservesItsSnapshot(string returned, bool proven)
    {
        var result = await ResultAsync(
            "public static class C { static void Bump(ref Counter c) { c.Value++; } "
                + "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); "
                + "Counter counter = default; counter.Value = n; int before = counter.Value; "
                + "void Tick() => Bump(ref counter); System.Action tick = Tick; tick(); "
                + "return " + returned + "; } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("source.Process(2); return cache == null && key == 0 ? 0 : 1;", false)]
    [TestCase("try { source.Process(1); } catch { return cache == null && key == 0 ? 0 : 1; } return 0;", false)]
    [TestCase("source.Process(2); return n;", true)]
    public async Task ADelayedRefCallbackCanChangeTheCapturedCache(string resultExpression, bool proven)
    {
        var result = await ResultAsync(
            "public sealed class Source { System.Action<ulong> callback; "
                + "public void Register(System.Action<ulong> action) => callback = action; "
                + "public void Process(ulong value) => callback(value); } "
                + "public static class C { public static int M(Source source, int n) { "
                + "Contract.Requires(n == 0); Contract.Ensures(Contract.Result<int>() == n); "
                + "object cache = null; ulong key = 0; source.Register(value => Update(value, ref cache, ref key)); "
                + resultExpression + " } "
                + "static void Update(ulong value, ref object last, ref ulong previous) { "
                + "last = new object(); previous = value; if (value == 1) throw new System.Exception(); } }"
        );
        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task LambdasInsideAnOmittedCallAllocateNothing()
    {
        var result = await ResultAsync(
            "public static class C { [System.Diagnostics.Conditional(\"ABSENT\")] static void Sink(System.Func<System.Func<int>> f) { } "
                + "[ZeroAllocations] public static void M(int n) { Sink(() => () => n); } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static System.Func<int> M(int n) { if (n < 0) { n = 0; } return () => n; }", true)]
    [TestCase("public System.Func<int> M() { return () => field; }", true)]
    [TestCase("public static System.Func<int,int> M() { return x => x + 1; }", false)]
    [TestCase("public static int M(int n) { if (n != n) { System.Func<int> f = () => n; f(); } return n; }", false)]
    public async Task LambdasAreNeverAllocationFree(string member, bool definite)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public sealed class C { private int field; [ZeroAllocations] " + member + " }");

        Assert.That(
            result.Outcome,
            Is.EqualTo(definite ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Unknown),
            result.Reason.ToString()
        );
    }

    [Test]
    public async Task NonCapturingLambdaDoesNotBlockOwnerStorageProof()
    {
        var result = await ResultAsync(
            "public static class C { [EnforcePure] public static int M(int[] a) { "
                + "int Local() => a.Length; System.Func<int> f = () => 1; return Local() + a.Length; } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturingLambdaWithReadOnlyLocalFunctionProvesPure()
    {
        var result = await ResultAsync(
            "public static class C { [EnforcePure] public static int M(int[] a) { "
                + "int Local() => a.Length; System.Func<int> f = () => a.Length; return Local() + a.Length; } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturingLambdaStillRefusesWritingLocalOverOwnerReferenceStorage()
    {
        var result = await ResultAsync(
            "public static class C { [EnforcePure] public static int M(int[] a) { "
                + "int Local() { a = null; return 0; } System.Func<int> f = () => a.Length; return Local() + a.Length; } }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task NonCapturingLambdaIsRefusedWhenTheOwnerInventoryIsIncomplete()
    {
        var reads = string.Concat(Enumerable.Repeat("System.GC.KeepAlive(a); ", 1100));
        var result = await ResultAsync(
            "public static class C { [EnforcePure] public static int M(int[] a) { "
                + "System.Func<int> f = () => 1; "
                + reads
                + "return a.Length; } }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static System.Linq.Expressions.Expression<System.Func<int>> M() { return () => 1; }")]
    public async Task ExpressionTreesStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync("public static class C { " + member + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task CatchFilterRunsBeforeAnEarlierFinallyReadsCapturedStorage()
    {
        const string source = """
            public static class C {
                public static int M(System.Func<System.Action, bool> run) {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    if (run == null) return 1;
                    string s = "x";
                    int n = 1;
                    try {
                        try { throw null; }
                        finally { n = s == null ? 0 : 1; }
                    }
                    catch (System.NullReferenceException) when (run(() => s = null)) { return n; }
                }
            }
            """;
        var result = await ResultAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task LaterFilterCanExposeADelegateBeforeItsFirstTextualUse()
    {
        const string source = """
            public static class C {
                public static int M(System.Func<System.Func<string>, bool> run) {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    if (run == null) return 1;
                    string s = "x";
                    System.Func<string> read = () => s;
                    int n = 1;
                    try {
                        try { throw null; }
                        finally { n = s == null ? 0 : 1; _ = read; }
                    }
                    catch (System.NullReferenceException) when (run(read)) { return n; }
                }
            }
            """;
        var result = await ResultAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Run(() => value = null, value);")]
    [TestCase("Run(() => value = null, value); if (value == null) return;")]
    public async Task PassingACopyDoesNotProtectTheCapturedCell(string body)
    {
        var result = await ResultAsync(
            "public static class C { static void Run(System.Action action, string copy) => action(); "
                + "public static void M(string value) { Contract.Requires(value != null); Contract.Ensures(value != null); "
                + body + " } }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(Types + source + "\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
