using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class PointerReadAndWorkBudgetTests
{
    private const string Preamble = """
        #nullable enable
        using System;
        using SharpProof.Attributes;

        public unsafe struct Packet
        {
            public fixed byte Bytes[16];
            public fixed int Ints[4];
            public fixed double Doubles[4];
            public fixed bool Bools[4];
        }
        public sealed class Holder
        {
            public Packet Header;
        }
        public struct Point
        {
            public int X;
            public int Y;
        }
        public struct NestedPoint
        {
            public Point Inner;
        }
        public static unsafe class Addresses
        {
            public static int* Select(int* p) => p;
        }
        """;

    [TestCase("[DoesNotThrow] public static unsafe byte M(Packet p) => p.Bytes[0];")]
    [TestCase("[EnforcePure] public static unsafe byte M(Packet p) => p.Bytes[15];")]
    [TestCase("[ZeroAllocations] public static unsafe byte M(Packet p) => p.Bytes[3];")]
    [TestCase("[DoesNotThrow] public static unsafe int M(Packet p, int i) { if (i >= 0 && i < 4) return p.Ints[i]; return 0; }")]
    [TestCase("[ZeroAllocations] public static unsafe int M(Packet p, int i) { if (i >= 0 && i < 4) return p.Ints[i]; return 0; }")]
    [TestCase("[EnforcePure] public static unsafe double M(Packet p, int i) { if (i >= 0 && i < 4) return p.Doubles[i]; return 0; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i) { if (i >= 0 && i < 16) p.Bytes[i] = 1; }")]
    [TestCase("[EnforcePure] public static unsafe void M(Packet p, uint i) { if (i < 4) p.Ints[i] = 1; }")]
    [TestCase("[ZeroAllocations] public static unsafe void M(Packet p, ulong i) { if (i < 4) p.Ints[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i) { if (i >= 0 && i < 16) p.Bytes[i] = (byte)(i = 16); }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Holder h, int i) { if (h != null && i >= 0 && i < 16) h.Header.Bytes[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Holder h, uint i) { if (h != null && i < 4) h.Header.Bools[i] = (h = null!) == null; }")]
    [TestCase(
        "public static unsafe int M(int[] a, nint addr) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = *(int*)addr; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M<T>(int[] a, nint addr) where T : unmanaged { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = *(T*)addr; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, nint addr) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = ((Point*)addr)->X; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = *p; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; int* local = p; var v = *local; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int x) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = *&x; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, Point s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var v = (&s)->X; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; *p = 2; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(int* p, int i) { Contract.Ensures(Contract.Result<int>() == 1); p[i] = 3; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(int* p) { Contract.Ensures(Contract.Result<int>() == 1); var data = *Addresses.Select(p); return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(int** rows, int i) { Contract.Ensures(Contract.Result<int>() == 1); *rows[i] = 3; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(int* p, int* q) { Contract.Ensures(Contract.Result<int>() == 1); var data = *(p = q); return p == q ? 1 : 0; }"
    )]
    [TestCase(
        "public static unsafe int M(Point* p) { Contract.Ensures(Contract.Result<int>() == 1); p->X = 3; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(NestedPoint* p) { Contract.Ensures(Contract.Result<int>() == 1); p->Inner.X = 3; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(NestedPoint* p, int i) { Contract.Ensures(Contract.Result<int>() == 1); p[i].Inner.Y = 3; return 1; }"
    )]
    [TestCase(
        "public static unsafe int M(Packet p, int i) { Contract.Ensures(Contract.Result<int>() == 1); p.Bytes[i] = 1; return 1; }"
    )]
    public async Task SoundClaimsOnPointerAndFixedBufferReadsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(Preamble + "\npublic static class C { " + member + " }\n");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static unsafe byte M(Packet p, int i) => p.Bytes[i];")]
    [TestCase("[EnforcePure] public static unsafe byte M(Packet p, int i) => p.Bytes[i];")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i) { p.Bytes[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i) { if (i < 16) p.Bytes[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, ulong i) { if (i == 4294967296UL) p.Ints[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i) { if (i >= 16) p.Bytes[i] = (byte)(i = 0); }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Holder h, int i) { if (i >= 0 && i < 16) h.Header.Bytes[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Holder h, Holder other, uint i) { if (other != null && i < 4) h.Header.Bools[i] = (h = other) != null; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p, int i, int v) { if (i >= 0 && i < 16) p.Bytes[i] = checked((byte)v); }")]
    [TestCase("[EnforcePure] public static unsafe void M(Holder h, int i) { if (h != null && i >= 0 && i < 16) h.Header.Bytes[i] = 1; }")]
    [TestCase("[EnforcePure] public static unsafe void M(ref Packet p, uint i) { if (i < 4) p.Ints[i] = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe int M(nint addr) => *(int*)addr;")]
    [TestCase("[EnforcePure] public static unsafe int M(nint addr) => *(int*)addr;")]
    [TestCase("[ZeroAllocations] public static unsafe int M(nint addr) => *(int*)addr;")]
    [TestCase("[DoesNotThrow] public static unsafe T M<T>(nint addr) where T : unmanaged => *(T*)addr;")]
    [TestCase("[EnforcePure] public static unsafe T M<T>(nint addr) where T : unmanaged => *(T*)addr;")]
    [TestCase("[ZeroAllocations] public static unsafe T M<T>(nint addr) where T : unmanaged => *(T*)addr;")]
    [TestCase("[DoesNotThrow] public static unsafe int M(nint addr, int i) => ((int*)addr)[i];")]
    [TestCase("[DoesNotThrow] public static unsafe void M(nint addr) { if (*(int*)addr != 0) throw new InvalidOperationException(); }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(Packet p) { if (p.Bytes[0] != 0) throw new InvalidOperationException(); }")]
    [TestCase("[EnforcePure] public static unsafe void M(int* p) { *p = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(int* p) { *p = 1; }")]
    [TestCase("[DoesNotThrow] public static unsafe void M(NestedPoint* p) { p->Inner.X = 1; }")]
    [TestCase("[EnforcePure] public static unsafe void M(NestedPoint* p) { p->Inner.X = 1; }")]
    [TestCase(
        "public static unsafe int M(int[] a, NestedPoint* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; p->Inner.X = 2; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; *p = 2; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); *&x = 2; return x; }"
    )]
    [TestCase(
        "public static unsafe int M(int[] a, int* p) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; *Addresses.Select(p) = 2; return a[0]; }"
    )]
    [TestCase(
        "public static unsafe int M(int* p, int* q) { Contract.Ensures(Contract.Result<int>() == 1); var data = *(p = q); return p != q ? 1 : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static unsafe int M(int** rows, int i) => *rows[i];")]
    [TestCase(
        "public static unsafe long M(int* p) { Contract.Ensures(Contract.Result<long>() == 0); return (long)p; }"
    )]
    [TestCase(
        "public static unsafe int M(int* p) { Contract.Ensures(Contract.Result<int>() == 1); var q = p + 1; return q == p ? 1 : 0; }"
    )]
    public async Task UnsoundClaimsOnPointerAndUncheckedFixedBufferReadsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(Preamble + "\npublic static class C { " + member + " }\n");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task PureMethodCallingLargeServiceClassIsProvenWithinWorkBudget()
    {
        var members = string.Concat(Enumerable.Range(0, 400).Select(i => $"public int M{i}() => {i};\n"));
        var source = $$"""
            #nullable enable
            using SharpProof.Attributes;
            public sealed class BigService
            {
                {{members}}
            }
            public static class C
            {
                [EnforcePure]
                public static int M(BigService s)
                {
                    Contract.Requires(s != null);
                    return s.M0() + s.M1() + s.M2();
                }
            }
            """;

        var result = await ResultAsync(source);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = TestCompilation.Create("PointerReadWorkBudgetWorker", [("Subject.cs", source)], allowUnsafe: true);
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net8.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            token
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, token);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
