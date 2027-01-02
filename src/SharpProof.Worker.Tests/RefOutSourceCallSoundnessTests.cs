using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class RefOutSourceCallSoundnessTests
{
    [Test]
    public async Task ProtectedCallsExposeWritesAtThePointTheyOccur()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class C
            {
                static void Fail(out int n) { throw new System.Exception(); }
                static void Publish(out int n) { n = 3; throw new System.Exception(); }
                static void Update(ref int n)
                {
                    try { n = 1; throw new System.Exception(); }
                    finally { n = 2; }
                }
                static void Recurse(int depth, ref int n)
                {
                    if (depth == 0) { n = 1; throw new System.Exception(); }
                    Recurse(depth - 1, ref n);
                }

                public static int BeforeWrite()
                {
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int n = 7;
                    try { Fail(out n); } catch { return n; }
                    return 0;
                }
                public static int AfterWrite()
                {
                    Contract.Ensures(Contract.Result<int>() == 3);
                    int n = 7;
                    try { Publish(out n); } catch { return n; }
                    return 0;
                }
                public static int StaleOutput()
                {
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int n = 7;
                    try { Publish(out n); } catch { return n; }
                    return 0;
                }
                public static int FilterThenCleanup()
                {
                    Contract.Ensures(Contract.Result<int>() == 2);
                    int n = 0;
                    try { Update(ref n); }
                    catch (System.Exception) when (n == 1) { return n; }
                    return 0;
                }
                public static int StaleFilter()
                {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    int n = 0;
                    try { Update(ref n); }
                    catch (System.Exception) when (n == 1) { return n; }
                    return 0;
                }
                public static int StaleRecursiveOutput()
                {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    int n = 0;
                    try { Recurse(1, ref n); } catch { return n; }
                    return 0;
                }
            }
            """;
        await AssertPostconditions(source, ["BeforeWrite", "AfterWrite", "FilterThenCleanup"],
            ["StaleOutput", "StaleFilter", "StaleRecursiveOutput"]);
    }

    [TestCase("try { S.Zero(ref x, true); } catch { return 10 / x; } return 0;")]
    [TestCase("try { S.Zero(ref x, false); } catch { return 0; } return 10 / x;")]
    [TestCase("try { S.FillZero(out x); } catch { return 0; } return 10 / x;")]
    [TestCase("static void LocalZero(ref int n, bool fail) { var r = __makeref(n); n = 0; if (fail) throw new System.Exception(); } try { LocalZero(ref x, true); } catch { return 10 / x; } return 0;")]
    public async Task OpaqueStaticStructAndLocalRefOutCallsInvalidateOutputsOnBothExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct S
            {
                public static void Zero(ref int n, bool fail)
                {
                    var r = __makeref(n);
                    n = 0;
                    if (fail) throw new System.Exception();
                }
                public static void FillZero(out int n)
                {
                    int m = 0;
                    var r = __makeref(m);
                    n = 0;
                }
            }
            public static class C
            {
                [DoesNotThrow] public static int M() { int x = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Normalize(ref this); return 10 / X;")]
    [TestCase("try { NormalizeAndThrow(ref this); } catch { return 10 / X; } return 0;")]
    public async Task RefThisInvalidatesModeledStructReceiverOnBothExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct Counter
            {
                public int X;
                private static void Normalize(ref Counter c) { var r = __makeref(c); c.X = 0; }
                private static void NormalizeAndThrow(ref Counter c) { var r = __makeref(c); c.X = 0; throw new System.Exception(); }
                [DoesNotThrow] public int Target() { X = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Counter.Target", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Clear(ref item.X);")]
    [TestCase("try { ClearAndThrow(out item.X); } catch { }")]
    [TestCase("ClearBoth(ref item, ref item.X);")]
    public async Task FieldReferencesInvalidateTheContainingStructOnNormalAndExceptionalExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct Counter
            {
                public int X;
                private static void Clear(ref int value) => value = 0;
                private static void ClearAndThrow(out int value) { value = 0; throw new System.Exception(); }
                private static void ClearBoth(ref Counter item, ref int value) { item.X = 1; value = 0; }
                public static int Target()
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    Counter item = default;
                    item.X = 1;
                    {{body}}
                    return item.X;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Counter.Target", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task LeadingBeforeFieldInitRefOutCallKeepsEffectsUnknownAndRejectsEarlierReads()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class Box { public int Value; }
            public static class Parser
            {
                private static readonly int s_seed = System.Environment.ProcessorCount;
                public static bool TryParse(string text, out int value) { value = s_seed; return text != null; }
                public static void Step(ref int value) { value += s_seed; }
                public static int ReadIn(in int value) => value + s_seed;
            }
            public readonly struct Offset
            {
                public readonly int X;
                public Offset(int x) { X = x; }
                public static readonly Offset Seed = new Offset(System.Environment.TickCount);
                public static Offset operator +(in Offset a, in Offset b) => new Offset(a.X + b.X + Seed.X);
            }
            public static class C
            {
                public static int LeadingOperator(Offset a, Offset b)
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    _ = a + b;
                    return 1;
                }
                [EnforcePure] public static Offset OperatorPure(Offset a, Offset b) => a + b;
                [DoesNotThrow] public static Offset OperatorSafe(Offset a, Offset b) => a + b;
                public static int LeadingProven(string s)
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    _ = Parser.TryParse(s, out _);
                    return 1;
                }
                public static int LeadingComputed(int input)
                {
                    Contract.Ensures(Contract.Result<int>() == input);
                    int n = input + 1;
                    Parser.Step(ref n);
                    return input;
                }
                public static int LeadingWrapped(int input)
                {
                    Contract.Ensures(Contract.Result<int>() == input);
                    _ = input + Parser.ReadIn(in input);
                    return input;
                }
                public static int LeadingForgetsRef()
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    int x = 1;
                    Parser.Step(ref x);
                    return x;
                }
                [EnforcePure] public static int LeadingPure(string s) => Parser.TryParse(s, out var x) ? x : 0;
                [DoesNotThrow] public static int LeadingSafe(string s) => Parser.TryParse(s, out var x) ? x : 0;
                public static int AfterRead(Box b, string s)
                {
                    Contract.Requires(b != null);
                    Contract.Requires(b.Value == 1);
                    Contract.Ensures(Contract.Result<int>() == 1);
                    int before = b.Value;
                    _ = Parser.TryParse(s, out _);
                    return before;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var provenClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.LeadingProven", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        Assert.That(
            response.ClaimResults.Single(item => item.ClaimId == provenClaim.ClaimId).Outcome,
            Is.EqualTo(WorkerClaimOutcome.Proven)
        );

        foreach (var name in new[] { "LeadingComputed", "LeadingWrapped", "LeadingOperator" })
        {
            var claim = response.Manifest.Claims.Single(item =>
                item.CallableId.Contains("C." + name, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
            );
            var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), name + ": " + result.Reason);
        }

        var forgetsClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.LeadingForgetsRef", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var forgetsResult = response.ClaimResults.Single(item => item.ClaimId == forgetsClaim.ClaimId);
        Assert.That(forgetsResult.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(forgetsResult.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));

        foreach (var name in new[] { "LeadingPure", "LeadingSafe", "OperatorPure", "OperatorSafe" })
        {
            var claim = response.Manifest.Claims.Single(item =>
                item.CallableId.Contains("C." + name, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
            );
            var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
            Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), name + ": " + result.Reason);
        }

        var afterReadClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.AfterRead", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var afterReadResult = response.ClaimResults.Single(item => item.ClaimId == afterReadClaim.ClaimId);
        Assert.That(afterReadResult.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(afterReadResult.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    // An unmodeled struct receiver has no slot, so its field reads are never
    // assumed stable. What a stale fact could survive in is the heap: the call
    // must invalidate it, while values copied out beforehand stay known.
    [TestCase("public struct Meter { public int Value; public double Scale; ")]
    [TestCase("public struct Meter<T> { public int Value; public T Item; ")]
    [TestCase("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] public struct Meter { "
        + "[System.Runtime.InteropServices.FieldOffset(0)] public int Value; [System.Runtime.InteropServices.FieldOffset(0)] public int Overlap; ")]
    public async Task PassingAFieldOfAnUntrackedStructReceiverInvalidatesTheHeap(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        const string prefix = "(int[] a) { Contract.Ensures(Contract.Result<int>() == 1); if (a == null || a.Length == 0) return 1; ";
        var source = "using SharpProof.Attributes; public sealed class Sink { public Sink(ref int n, int[] a) { n = 0; a[0] = 0; } } "
            + declaration
            + "static void Zero(ref int n, int[] a) { n = 0; a[0] = 0; } "
            + "public int WithoutCall" + prefix + "a[0] = 1; return a[0]; } "
            + "public int CopyBeforeCall" + prefix + "a[0] = 1; int copy = a[0]; Zero(ref Value, a); return copy; } "
            + "public int CopyBeforeConstructor" + prefix + "a[0] = 1; int copy = a[0]; new Sink(ref Value, a); return copy; } "
            + "public int ElementAfterCall" + prefix + "a[0] = 1; Zero(ref Value, a); return a[0]; } "
            + "public int ElementAfterConstructor" + prefix + "a[0] = 1; new Sink(ref Value, a); return a[0]; } "
            + "public int FieldAfterCall" + prefix + "if (Value != 1) return 1; Zero(ref Value, a); return Value; } "
            + "public int FieldAfterFrameworkCall" + prefix + "if (Value != 1) return 1; System.Threading.Volatile.Write(ref Value, 0); return Value; } }";

        await AssertPostconditions(source, ["WithoutCall", "CopyBeforeCall", "CopyBeforeConstructor"],
            ["ElementAfterCall", "ElementAfterConstructor", "FieldAfterCall", "FieldAfterFrameworkCall"]);
    }

    // Each claim is proven without the call, and values copied out beforehand
    // stay known. The verifier also makes field reads after an opaque call
    // unknown by itself, so these results hold even for a call that forgot no
    // slot. UntrackedReferencePlaceLoweringTests checks the slot in isolation.
    [TestCase("Calls.Zero(ref @);")]
    [TestCase("new Sink(ref @);")]
    [TestCase("System.Threading.Volatile.Write(ref @, 0);")]
    [TestCase("int.TryParse(\"0\", out @);")]
    public async Task PassingAFieldOfATrackedStructLeavesNoStaleValue(string call)
    {
        ArgumentNullException.ThrowIfNull(call);

        const string ensures = "Contract.Ensures(Contract.Result<int>() == 1); ";
        const string local = "() { " + ensures + "Point p = default; p.X = 1; ";
        const string receiver = "() { " + ensures + "if (X != 1) return 1; ";
        var localCall = call.Replace("@", "p.X", StringComparison.Ordinal);
        var receiverCall = call.Replace("@", "X", StringComparison.Ordinal);
        var source = "using SharpProof.Attributes; public sealed class Sink { public Sink(ref int n) { n = 0; } } "
            + "public static class Calls { public static void Zero(ref int n) { n = 0; } } "
            + "public struct Point { public int X; public int Y; } public static class Locals { "
            + "public static int LocalWithoutCall" + local + "return p.X; } "
            + "public static int LocalValueCopy" + local + "int copy = p.X; " + localCall + " return copy; } "
            + "public static int LocalAfterCall" + local + localCall + " return p.X; } } "
            + "public struct Receiver { public int X; "
            + "public int ReceiverWithoutCall" + receiver + "return X; } "
            + "public int ReceiverValueCopy" + receiver + "int copy = X; " + receiverCall + " return copy; } "
            + "public int ReceiverAfterCall" + receiver + receiverCall + " return X; } }";

        await AssertPostconditions(source, ["LocalWithoutCall", "LocalValueCopy", "ReceiverWithoutCall", "ReceiverValueCopy"],
            ["LocalAfterCall", "ReceiverAfterCall"]);
    }

    // Statics have no slot, and one slot can back several arguments. Every place must
    // be forgotten on both exits, while locals that no argument exposes stay known.
    [Test]
    public async Task PassingStaticAndOverlappingPlacesLeavesNoStaleValue()
    {
        const string ensures = "() { Contract.Ensures(Contract.Result<int>() == 1); ";
        const string points = ensures + "Point p = default, q = default; p.X = 1; q.X = 1; ";
        const string source = "using SharpProof.Attributes; public struct Point { public int X; public int Y; } "
            + "public static class Store { public static int Count; } "
            + "public sealed class Sink { public Sink(ref int n) { n = 0; } public Sink(ref int n, in int m) { n = m - 1; } "
            + "public Sink(in int n, int[] a) { a[0] = n - 1; throw new System.InvalidOperationException(); } } "
            + "public static class Calls { public static void Zero(ref int n) { n = 0; } "
            + "public static void Fail(ref int n) { n = 0; throw new System.InvalidOperationException(); } "
            + "public static void Lower(ref int n, in int m) { n = m - 1; } "
            + "public static int First(ref int a, ref int b) { a = 1; b = 0; return a; } "
            + "public static void Clear(ref int a, ref int b) { a = 0; b = 0; } } public static class Subject { "
            + "public static int DistinctResult" + ensures + "int n = 1, m = 1; return Calls.First(ref n, ref m); } "
            + "public static int RepeatedLocalResult" + ensures + "int n = 1; return Calls.First(ref n, ref n); } "
            + "public static int ProtectedInputKeepsLocal" + ensures + "int n = 1, copy = 1; var a = new int[1]; "
            + "try { new Sink(in n, a); } catch (System.InvalidOperationException) { return copy; } return copy; } "
            + "public static int ElementAfterProtectedInput" + ensures + "int n = 1; var a = new int[1]; a[0] = 1; "
            + "try { new Sink(in n, a); } catch (System.InvalidOperationException) { return a[0]; } return 1; } "
            + "public static int RepeatedStaticResult" + ensures + "return Calls.First(ref Store.Count, ref Store.Count); } "
            + "public static int StaticCallKeepsLocal" + ensures + "int copy = 1; Calls.Zero(ref Store.Count); return copy; } "
            + "public static int StaticConstructorKeepsLocal" + ensures + "int copy = 1; new Sink(ref Store.Count); return copy; } "
            + "public static int ComponentsCopy" + points + "int copy = q.X; Calls.Clear(ref p.X, ref q.X); return copy; } "
            + "public static int AliasedInputCopy" + ensures + "int n = 1; int copy = n; Calls.Lower(ref n, in n); return copy; } "
            + "public static int AliasedConstructorInputCopy" + ensures + "int n = 1; int copy = n; new Sink(ref n, in n); return copy; } "
            + "public static int StaticAfterCall" + ensures + "Store.Count = 1; Calls.Zero(ref Store.Count); return Store.Count; } "
            + "public static int StaticAfterThrow" + ensures
            + "Store.Count = 1; try { Calls.Fail(ref Store.Count); } catch (System.InvalidOperationException) { return Store.Count; } return 1; } "
            + "public static int StaticAfterConstructor" + ensures + "Store.Count = 1; new Sink(ref Store.Count); return Store.Count; } "
            + "public static int FirstComponentAfterCall" + points + "Calls.Clear(ref p.X, ref q.X); return p.X; } "
            + "public static int SecondComponentAfterCall" + points + "Calls.Clear(ref p.X, ref q.X); return q.X; } "
            + "public static int RepeatedComponentAfterCall" + points + "Calls.Clear(ref p.X, ref p.X); return p.X; } "
            + "public static int AliasedInputAfterCall" + ensures + "int n = 1; Calls.Lower(ref n, in n); return n; } "
            + "public static int AliasedInputAfterConstructor" + ensures + "int n = 1; new Sink(ref n, in n); return n; } }";

        await AssertPostconditions(source,
            ["DistinctResult", "ProtectedInputKeepsLocal", "StaticCallKeepsLocal", "StaticConstructorKeepsLocal", "ComponentsCopy", "AliasedInputCopy", "AliasedConstructorInputCopy"],
            ["StaticAfterCall", "StaticAfterThrow", "StaticAfterConstructor", "FirstComponentAfterCall", "SecondComponentAfterCall",
                "RepeatedComponentAfterCall", "AliasedInputAfterCall", "AliasedInputAfterConstructor",
                "RepeatedLocalResult", "RepeatedStaticResult", "ElementAfterProtectedInput"]);
    }

    [Test]
    public async Task NestedReferenceArgumentsEvaluateTheirRootAndForgetTheOwner()
    {
        const string input = "(Bucket[] a) { Contract.Requires(a != null && a.Length > 0); ";
        const string one = "Contract.Ensures(Contract.Result<int>() == 1); ";
        const string zero = "Contract.Ensures(Contract.Result<int>() == 0); ";
        const string output = "int i = 0; Set(out a[i++].Value.X, 7); return i; } ";
        const string inputOutput = "int i = 0; Update(ref a[i++].Value.X, 7); return i; } ";
        const string missing = "Bucket[] a = null; int i = 0; try { Set(out a[i++].Value.X, i++); } "
            + "catch (System.NullReferenceException) { return i; } return -1; } ";
        const string empty = "var a = new Bucket[0]; int i = 0; try { Update(ref a[i++].Value.X, i++); } "
            + "catch (System.IndexOutOfRangeException) { return i; } return -1; } ";
        const string source = "using SharpProof.Attributes; public struct Leaf { public int X; } "
            + "public struct Bucket { public Leaf Value; } public static class Subject { "
            + "static void Set(out int x, int n) { var marker = __makeref(n); x = n; } "
            + "static void Update(ref int x, int n) { var marker = __makeref(n); x = n; } "
            + "public static int OutIndex" + input + one + output
            + "public static int RefIndex" + input + one + inputOutput
            + "public static int MissingRoot() { " + one + missing
            + "public static int EmptyRoot() { " + one + empty
            + "public static int CheckedIndex() { " + one
            + "Bucket[] a = null; int i = 0; try { Set(out a[checked(int.MaxValue + ++i)].Value.X, i++); } "
            + "catch (System.OverflowException) { return i; } return -1; } "
            + "public static int CopyBeforeWrite() { " + zero
            + "Bucket item = default; int copy = item.Value.X; Set(out item.Value.X, 7); return copy; } "
            + "public static int StaleOutIndex" + input + zero + output
            + "public static int StaleRefIndex" + input + zero + inputOutput
            + "public static int StaleMissingRoot() { " + zero + missing
            + "public static int StaleEmptyRoot() { " + zero + empty
            + "public static int StaleOwner() { " + zero
            + "Bucket item = default; Set(out item.Value.X, 7); return item.Value.X; } }";

        await AssertPostconditions(source,
            ["OutIndex", "RefIndex", "MissingRoot", "EmptyRoot", "CheckedIndex", "CopyBeforeWrite"],
            ["StaleOutIndex", "StaleRefIndex", "StaleMissingRoot", "StaleEmptyRoot", "StaleOwner"]);
    }

    [Test]
    public async Task RecursiveInAndExplicitIndexerCallsPreserveStorageSoundness()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class ExplicitIndexer
            {
                public static int Shared;
                static ExplicitIndexer() { Shared = System.Environment.TickCount; }
                public int this[in int index] => index + Shared;
            }
            public static class Subject
            {
                static int Rec(int n, in int x)
                {
                    if (n <= 0) return x;
                    ExplicitIndexer.Shared = 0;
                    return Rec(n - 1, in x);
                }

                public static int RecursiveInKeepsUnrelatedLocal(int n)
                {
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int keep = 7;
                    int x = 0;
                    Rec(n, in x);
                    return keep;
                }
                public static int RecursiveInFilterKeepsUnrelatedLocal(int n)
                {
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int keep = 7;
                    int x = 0;
                    try { Rec(n, in x); }
                    catch (System.Exception) when (x == 7) { return keep; }
                    return keep;
                }
                public static int ExplicitIndexerKeepsUnrelatedLocal(ExplicitIndexer box)
                {
                    Contract.Requires(box != null);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int keep = 7;
                    int idx = 0;
                    _ = box[in idx];
                    return keep;
                }

                public static int StaleInParamAfterRecursion(int n, in int x)
                {
                    Contract.Requires(x == 7);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    if (n <= 0) return x;
                    StaleInParamAfterRecursion(n - 1, in x);
                    return x;
                }
                public static int StaleInParamAfterFilter(int n, in int x)
                {
                    Contract.Requires(x == 7);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    try { Rec(n, in x); }
                    catch (System.Exception) when (x == 7) { return x; }
                    return x;
                }
                public static int StaleLocalAfterExplicitIndexer(ExplicitIndexer box)
                {
                    Contract.Requires(box != null);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    int x = 7;
                    _ = box[in x];
                    return x;
                }
                public static int StaleStaticAfterExplicitIndexer(ExplicitIndexer box)
                {
                    Contract.Requires(box != null);
                    Contract.Ensures(Contract.Result<int>() == 7);
                    ExplicitIndexer.Shared = 7;
                    int x = 0;
                    _ = box[in x];
                    return ExplicitIndexer.Shared;
                }
            }
            """;

        await AssertPostconditions(source,
            ["RecursiveInKeepsUnrelatedLocal", "RecursiveInFilterKeepsUnrelatedLocal", "ExplicitIndexerKeepsUnrelatedLocal"],
            ["StaleInParamAfterRecursion", "StaleInParamAfterFilter", "StaleLocalAfterExplicitIndexer", "StaleStaticAfterExplicitIndexer"]);
    }

    private static async Task AssertPostconditions(string source, string[] proven, string[] stale)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        using (Assert.EnterMultipleScope())
        {
            foreach (var name in proven.Concat(stale))
            {
                var claim = response.Manifest.Claims.Single(item =>
                    item.CallableId.Contains("." + name, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
                );
                var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
                Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven.Contains(name)), name + ": " + result.Reason);
                // An abstaining body would satisfy the stale cases without testing them.
                Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), name);
                Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable), name);
            }
        }
    }
}
