using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class PointerSignatureVerificationTests
{
    private const string SupportingTypes = """
        using SharpProof.Attributes;
        public static unsafe class PointerHelpers
        {
            public static int* Identity(int* p) => p;
            public static void Clear(out int* p) { p = null; }
            public static void Assign(ref int* p, int* q) { p = q; }
            [System.Runtime.InteropServices.DllImport("native")]
            public static extern void NativeCall(void* p);
        }
        """;

    [TestCase("[DoesNotThrow] public static void M(int* p) { }")]
    [TestCase("[EnforcePure] public static int* M(int* p) => p;")]
    [TestCase("[DoesNotThrow] public static int* M(int* p) => p + 1;")]
    [TestCase("[DoesNotThrow] public static long M(int* p) => (long)p;")]
    [TestCase("[DoesNotThrow] public static bool M(int* a, int* b) => a < b;")]
    [TestCase("[EnforcePure] public static bool M(byte* start, byte* end) => start < end;")]
    [TestCase("[DoesNotThrow] public static byte* M(byte* start, int n) => unchecked(start + n);")]
    [TestCase("[DoesNotThrow] public static long M(byte* start, byte* end) => end - start;")]
    [TestCase("[EnforcePure] public static nint M(byte* start) => (nint)start;")]
    [TestCase("[DoesNotThrow] public static byte* M(ulong address) => unchecked((byte*)address);")]
    [TestCase("[ZeroAllocations] public static int* M() => null;")]
    [TestCase("[EnforcePure] public static int* M() => default;")]
    [TestCase("[DoesNotThrow] public static int M(int* p) { if (p == null) return 0; return 1 / (p != null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M() { int* p = default; return 1 / (p == null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(int* p) { void* v = p; return 1 / ((int*)v == p ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(int* a, int* b) { if (a == b) return 1 / ((void*)a == (void*)b ? 1 : 0); return 0; }")]
    [TestCase("[EnforcePure] public static delegate*<int> M(delegate*<int> fn) => fn;")]
    [TestCase("[ZeroAllocations] public static delegate*<int> M() => null;")]
    [TestCase("[DoesNotThrow] public static int M(delegate*<int> fn) { if (fn == null) return 0; return 1 / (fn != null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static void M(out int* p) { p = null; }")]
    [TestCase("[DoesNotThrow] public static int M(out int* p) { p = null; return 1 / (p == null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static void M(ref int* p, int* q) { p = q; }")]
    [TestCase("[ZeroAllocations] public static void M(ref int* a, ref int* b) { var t = a; a = b; b = t; }")]
    [TestCase("[DoesNotThrow] public static void M(out delegate*<int> fn) { fn = null; }")]
    [TestCase("[EnforcePure] public static bool M(in int* p) => p != null;")]
    [TestCase("[DoesNotThrow] public static int M(out int* p) { PointerHelpers.Clear(out p); return 1 / (p == null ? 1 : 0); }")]
    [TestCase("public static bool M(int* p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<bool>()); return p != null; }")]
    [TestCase("public static bool M(int* p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<bool>()); void* v = p; return (int*)v == p && v != null; }")]
    [TestCase("public static bool M(int* a, byte* b) { Contract.Requires(a != null && a == b); Contract.Ensures(Contract.Result<bool>()); return b != null; }")]
    [TestCase("public static bool M(delegate*<int> fn) { Contract.Requires(fn != null); Contract.Ensures(Contract.Result<bool>()); return fn != null; }")]
    [TestCase("public static int M(int* p) { Contract.Ensures(Contract.Result<int>() == 1); return 1; }")]
    [TestCase("public static int M(delegate*<int> fn) { Contract.Ensures(Contract.Result<int>() == 1); var v = fn(); return 1; }")]
    [TestCase("public static int M(delegate* unmanaged[Cdecl]<int, int> fn, int x) { Contract.Ensures(Contract.Result<int>() == 1); var v = fn(x); return 1; }")]
    [TestCase("public static int M(delegate*<in int, void> fp) { Contract.Ensures(Contract.Result<int>() == 1); int x = 1; fp(in x); return 1; }")]
    [TestCase("public static int M(int* p) { Contract.Ensures(Contract.Result<int>() == 1); *p = 2; return 1; }")]
    public async Task SafePointerAndFunctionPointerClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(int* p) { return 1 / (p == null ? 0 : 1); }")]
    [TestCase("[DoesNotThrow] public static int M(delegate*<int> fn) { return 1 / (fn == null ? 0 : 1); }")]
    [TestCase("[DoesNotThrow] public static int M(int* a, byte* b) { return 1 / (a == b ? 0 : 1); }")]
    [TestCase("public static bool M(int* p) { Contract.Ensures(Contract.Result<bool>()); return p != null; }")]
    [TestCase("public static bool M(delegate*<int> fn) { Contract.Ensures(Contract.Result<bool>()); return fn != null; }")]
    public async Task CounterexamplesOnPointerInputsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static void M(out int* p) { p = null; }")]
    [TestCase("[EnforcePure] public static void M(ref int* p, int* q) { p = q; }")]
    [TestCase("[EnforcePure] public static void M(out delegate*<int> fn) { fn = null; }")]
    [TestCase("[DoesNotThrow] public static int M(ref int* a, ref int* b, int* nonNull) { a = null; b = nonNull; return 1 / (a == null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(in int* a, ref int* b, int* other) { if (a != null) return 0; b = other; return 1 / (a == null ? 1 : 0); }")]
    [TestCase("[DoesNotThrow] public static int M(delegate*<int> fn) => fn();")]
    [TestCase("[EnforcePure] public static int M(delegate*<int> fn) => fn();")]
    [TestCase("public static int M(delegate*<in int, void> fp) { Contract.Ensures(Contract.Result<int>() == 1); int x = 1; fp(in x); return x; }")]
    [TestCase("public static int M(delegate*<ref readonly int, void> fp) { Contract.Ensures(Contract.Result<int>() == 1); int x = 1; fp(in x); return x; }")]
    [TestCase("[DoesNotThrow] public static void M(int* p) { *p = 1; }")]
    [TestCase("[DoesNotThrow] public static byte* M(byte* p, int n) => checked(p + n);")]
    [TestCase("[DoesNotThrow] public static byte* M(ulong address) => checked((byte*)address);")]
    [TestCase("[DoesNotThrow] public static byte* M(byte* p, int n) => p + (1 / n);")]
    [TestCase("[DoesNotThrow] public static byte* M(byte* p, int* offsets) => p + *offsets;")]
    [TestCase("[DoesNotThrow] public static byte* M(byte* p, delegate*<int> next) => p + next();")]
    [TestCase("[EnforcePure] public static bool M(byte* start, byte* end, ref int n) => start + (n = 1) < end;")]
    [TestCase("[DoesNotThrow] public static void M(int* p) { PointerHelpers.NativeCall(p); }")]
    [TestCase("[EnforcePure] public static void M(int* p) { PointerHelpers.NativeCall(p); }")]
    public async Task PointerReferenceWritesAliasingAndNativeCallsAreNotFalselyProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable), "the member must lower");
    }

    [TestCase("[DoesNotThrow] public static int M(int* p) => *p;")]
    [TestCase("[DoesNotThrow] public static int M(int* p) => checked((int)p);")]
    public async Task UnsafePointerBodyOperationsRemainUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        var source = SupportingTypes + "\npublic static unsafe class C { " + member + " }\n";
        var compilation = TestCompilation.Create("PointerVerification", [("Subject.cs", source)], allowUnsafe: true);
        CompilationAssert.NoErrors(compilation);
        var token = TestContext.CurrentContext.CancellationToken;
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, token).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net8.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            token
        );
        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, token);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var target = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<Microsoft.CodeAnalysis.IMethodSymbol>().Single();
        var callableId = SemanticClaimIdentity.CreateCallableId(target);
        var claim = response.Manifest.Claims.Single(claim =>
            claim.CallableId == callableId
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
