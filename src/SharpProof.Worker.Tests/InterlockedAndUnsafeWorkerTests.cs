using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InterlockedAndUnsafeWorkerTests
{
    private const string Preamble = """
        using SharpProof.Attributes;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;
        using System.Threading;
        public sealed class Box
        {
            public int Value;
            public volatile int VolatileValue;
            public readonly int ReadOnlyValue;
            public Box(int value) { ReadOnlyValue = value; }
        }
        public readonly struct ReadOnlyCell
        {
            public readonly int Value;
            public ReadOnlyCell(int value) { Value = value; }
        }
        public struct MutableCell { public int Value; }
        """;

    [TestCase("Box b", "int keep = 4; Interlocked.Increment(ref b.Value); return keep == 4;", "Proven")]
    [TestCase("Box b", "b.Value = 0; Interlocked.Increment(ref b.Value); return b.Value == 0;", "Unknown")]
    [TestCase("Box b", "b.Value = 0; Interlocked.Increment(ref b.Value); return b.Value == 1;", "Unknown")]
    [TestCase("Box b, ref int alias", "int old = alias; Interlocked.Increment(ref b.Value); return alias == old;", "Unknown")]
    [TestCase("Box b", "b.VolatileValue = 0; Interlocked.Exchange(ref b.VolatileValue, 1); return b.VolatileValue == 1;", "Unknown")]
    [TestCase("int[] a", "int keep = 4; Interlocked.Increment(ref a[0]); return keep == 4;", "Proven")]
    [TestCase("int[] a", "a[0] = 0; Interlocked.Increment(ref a[0]); return a[0] == 0;", "Unknown")]
    [TestCase("int[] a", "int i = 0; Interlocked.Add(ref a[i++], i++); return i == 2;", "Proven")]
    [TestCase("int[] a", "int i = 0; if (a != null) return true; try { Interlocked.Add(ref a[i++], i++); } catch { return i == 1; } return false;", "Proven")]
    [TestCase("int[] a, ref int alias", "int old = alias; Interlocked.Increment(ref a[0]); return alias == old;", "Unknown")]
    [TestCase("Box[] items", "int i = 0; if (items != null) return true; try { Interlocked.Exchange(ref items[i++], null); } catch { return i == 1; } return false;", "Proven")]
    [TestCase("", "var c = new MutableCell { Value = 1 }; Interlocked.Increment(ref c.Value); return c.Value == 1;", "Unknown")]
    [TestCase("", "int x = 1; int keep = 7; Unsafe.As<int, float>(ref x) = 2.0f; return keep == 7;", "Proven")]
    [TestCase("", "int x = 1; Unsafe.As<int, float>(ref x) = 2.0f; return x == 1;", "Unknown")]
    [TestCase("", "int x = 1; Unsafe.As<int, int>(ref x) = (x = 5); return x == 5;", "Unknown")]
    [TestCase("", "int x = 1; try { Unsafe.As<int, float>(ref x) = 2.0f; } catch { return x == 1; } return true;", "Unknown")]
    [TestCase("Box b", "int before = b.ReadOnlyValue; Unsafe.AsRef(in b.ReadOnlyValue) = 99; return b.ReadOnlyValue == before;", "Unknown")]
    [TestCase("ReadOnlyCell c", "int before = c.Value; Unsafe.AsRef(in c.Value) = 99; return c.Value == before;", "Unknown")]
    [TestCase("in int x", "int before = x; Unsafe.AsRef(in x) = 99; return x == before;", "Unknown")]
    [TestCase("", "int keep = 4; Unsafe.SkipInit(out int x); return keep == 4;", "Proven")]
    [TestCase("", "Unsafe.SkipInit(out int x); return x == 0;", "Unknown")]
    [TestCase("byte[] b", "int keep = 4; var v = Unsafe.ReadUnaligned<int>(ref b[0]); return keep == 4;", "Proven")]
    [TestCase("byte[] b", "b[0] = 0; Unsafe.WriteUnaligned(ref b[0], 42); return b[0] == 0;", "Unknown")]
    [TestCase("byte[] d, byte[] s", "d[0] = 0; Unsafe.CopyBlockUnaligned(ref d[0], ref s[0], 4); return d[0] == 0;", "Unknown")]
    [TestCase("int[] a", "int i = 0; Unsafe.Add(ref a[i++], i++) = i++; return i == 3;", "Proven")]
    [TestCase("int[] a", "a[0] = 0; Unsafe.Add(ref a[0], 0) = 1; return a[0] == 0;", "Unknown")]
    [TestCase("int[] a, ref int alias", "int old = alias; Unsafe.Add(ref a[0], 0) = 1; return alias == old;", "Unknown")]
    [TestCase("byte[] b", "int x = 1; try { Unsafe.WriteUnaligned(ref Unsafe.As<int, byte>(ref x), 2); } catch { return x == 1; } return true;", "Unknown")]
    [TestCase("System.Span<byte> s", "int keep = 4; Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(s), 1); return keep == 4;", "Proven")]
    [TestCase("System.Span<int> s, ref int alias", "alias = 5; Interlocked.Increment(ref s[0]); return alias == 5;", "Unknown")]
    [TestCase("int[] a", "a[0] = 5; System.Span<int> s = a; Interlocked.Increment(ref s[0]); return a[0] == 5;", "Unknown")]
    public async Task InterlockedAndUnsafeInvalidateExposedAndHeapStorageWhilePreservingIndependentLocals(
        string parameters,
        string body,
        string outcome
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var source =
            Preamble
            + "\npublic static class Subject { public static bool Target("
            + parameters
            + ") { Contract.Ensures(Contract.Result<bool>()); "
            + body
            + " } }";
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("[EnforcePure] public static void Target(Box b) { Interlocked.Increment(ref b.Value); }")]
    [TestCase("[EnforcePure] public static void Target(int[] a) { Interlocked.Increment(ref a[0]); }")]
    [TestCase("[EnforcePure] public static void Target(Box b) { Interlocked.Exchange(ref b.VolatileValue, 1); }")]
    [TestCase("[EnforcePure] public static void Target(byte[] b) { Unsafe.WriteUnaligned(ref b[0], 1); }")]
    [TestCase("[EnforcePure] public static void Target(ref int x) { Unsafe.As<int, float>(ref x) = 1.0f; }")]
    [TestCase("[EnforcePure] public static void Target(Box b) { Unsafe.AsRef(in b.ReadOnlyValue) = 1; }")]
    [TestCase("[EnforcePure] public static int Target() { Unsafe.SkipInit(out int x); return x; }")]
    [TestCase("[DoesNotThrow] public static int Target(Box b) => Interlocked.Increment(ref b.Value);")]
    [TestCase("[DoesNotThrow] public static int Target(int[] a) => Interlocked.Increment(ref a[0]);")]
    [TestCase("[DoesNotThrow] public static int Target(byte[] b) => Unsafe.ReadUnaligned<int>(ref b[0]);")]
    [TestCase("[DoesNotThrow] public static void Target() { Unsafe.NullRef<int>() = 1; }")]
    [TestCase("[ZeroAllocations] public static int Target(Box b) => Interlocked.Increment(ref b.Value);")]
    public async Task InterlockedAndUnsafeEffectAndExceptionClaimsAreNeverFalselyProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = Preamble + "\npublic static class Subject { " + member + " }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("Subject.Target", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task UnsafeAsPointerEscapesLocalStorageAcrossSubsequentCalls()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public static class Subject
            {
                public static unsafe bool Target()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int x = 0;
                    void* ptr = Unsafe.AsPointer(ref x);
                    x = 1;
                    System.GC.KeepAlive(null);
                    return x == 1;
                }
            }
            """;
        var compilation = TestCompilation.Create(
            "UnsafeAsPointerEscape",
            [("Subject.cs", source)],
            allowUnsafe: true
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new SharpProof.CompilerCollector.ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            SharpProof.CompilerCollector.CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("public static unsafe bool M(int* p) { Contract.Ensures(Contract.Result<bool>()); int keep = 4; System.Threading.Interlocked.Increment(ref *p); return keep == 4; }")]
    [TestCase("public static unsafe bool M(int* p, int i) { Contract.Ensures(Contract.Result<bool>()); int keep = 4; System.Threading.Interlocked.Increment(ref p[i]); return keep == 4; }")]
    [TestCase("public static unsafe bool M() { Contract.Ensures(Contract.Result<bool>()); int x = 1; int keep = 4; System.Threading.Interlocked.Increment(ref *&x); return keep == 4; }")]
    public async Task InterlockedThroughPointerPreservesIndependentLocals(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await VerifyUnsafePointerClaimAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static unsafe bool M() { Contract.Ensures(Contract.Result<bool>()); int x = 1; System.Threading.Interlocked.Increment(ref *&x); return x == 1; }")]
    [TestCase("public static unsafe bool M() { Contract.Ensures(Contract.Result<bool>()); int x = 1; int* q = &x; System.Threading.Interlocked.Increment(ref *q); return x == 1; }")]
    public async Task InterlockedThroughPointerNeverProvesAliasedLocalUnchanged(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await VerifyUnsafePointerClaimAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyUnsafePointerClaimAsync(string member)
    {
        var source = "using SharpProof.Attributes;\npublic static unsafe class C { " + member + " }\n";
        var compilation = TestCompilation.Create(
            "InterlockedPointerVerification",
            [("Subject.cs", source)],
            allowUnsafe: true
        );
        CompilationAssert.NoErrors(compilation);
        var token = TestContext.CurrentContext.CancellationToken;
        var discovery = new SharpProof.CompilerCollector.ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            SharpProof.CompilerCollector.CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                token
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, token);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }

    [Test]
    public async Task ReadonlyStructMethodMutatingThisViaUnsafeAsRefIsNotProven()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public struct MutableBox
            {
                public int V;
                public readonly bool Mut()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int before = V;
                    ref MutableBox r = ref Unsafe.AsRef(in this);
                    r.V = 99;
                    return V == before;
                }
            }
            """;
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{result.Outcome}: {result.Reason}");
    }

    [Test]
    public async Task ReadonlyStructMethodMutatingThisFieldViaUnsafeAsRefIsNotProven()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public struct MutableBox
            {
                public int V;
                public readonly bool Mut()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int before = V;
                    Unsafe.AsRef(in this).V = 99;
                    return V == before;
                }
            }
            """;
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{result.Outcome}: {result.Reason}");
    }

    [Test]
    public async Task ReadonlyStructMethodCallingUnsafeAsRefOnThisIsNotProven()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public struct MutableBox
            {
                public int V;
                public readonly bool Mut()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int before = V;
                    _ = Unsafe.AsRef(in this);
                    return V == before;
                }
            }
            """;
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{result.Outcome}: {result.Reason}");
    }

    [Test]
    public async Task ReadonlyStructMethodMutatingThisViaUnsafeAsRefViaCallerIsNotProven()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public struct MutableBox
            {
                public int V;
                public readonly void Mut()
                {
                    ref MutableBox r = ref Unsafe.AsRef(in this);
                    r.V = 99;
                }
            }
            public static class Subject
            {
                public static bool Target()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    var b = new MutableBox { V = 1 };
                    b.Mut();
                    return b.V == 1;
                }
            }
            """;
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{result.Outcome}: {result.Reason}");
    }

    [Test]
    public async Task ReadonlyStructMethodReadingThisWithoutUnsafeAsRefPreservesValue()
    {
        const string source = """
            using SharpProof.Attributes;
            public struct MutableBox
            {
                public int V;
                public readonly bool ReadOnly()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int before = V;
                    int copy = V;
                    return V == before && copy == before;
                }
            }
            """;
        var result = await VerifySingleClaimAsync(
            source,
            WorkerClaimKind.Postcondition,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifySingleClaimAsync(
        string source,
        WorkerClaimKind kind,
        CancellationToken cancellationToken
    )
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(item => item.Kind == kind);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
