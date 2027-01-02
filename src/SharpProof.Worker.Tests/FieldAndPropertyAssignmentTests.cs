using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class FieldAndPropertyAssignmentTests
{
    private const string Types = """
        public struct Point
        {
            public int X;
            public int Y;
        }

        public struct Bucket
        {
            public Point Value;
            public int Total;
        }

        public struct Cell { public int N { get; set; } }
        public sealed class CellHolder { public Cell S; }

        public sealed class Box<T>
        {
            public T Value;
            public int Tag;
        }

        public sealed class ReadOnlyBox<T>
        {
            public readonly T Value;
            public readonly int Tag;

            public ReadOnlyBox(T value)
            {
                Tag = 1;
                Value = value;
            }
        }

        public sealed class StructHolder
        {
            public Point P;
            public int N;
            public Point AutoPoint { get; set; }
        }

        public sealed class VolatileFlag
        {
            public int Plain;
            public volatile bool Disposed;
            public static volatile bool GlobalDisposed;
            public static volatile object Shared;

            public void MarkDisposed()
            {
                Disposed = true;
            }

            public bool MarkAndReturn(bool value)
            {
                return Disposed = value;
            }
        }

        public sealed class ExplicitProps
        {
            public string Name { get; }
            public VolatileFlag Target { get; }

            public ExplicitProps(string? name, VolatileFlag? target)
            {
                Name = name ?? throw new System.ArgumentNullException(nameof(name));
                Target = target ?? throw new System.ArgumentNullException(nameof(target));
            }
        }
        """;

    [TestCase(
        "public static bool M(StructHolder h, Point p) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); h.P = p; return h.P.X == p.X; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(StructHolder h, Point p) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); h.N = 7; h.P = p; return h.N == 7; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(StructHolder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); h.P = default; return h.P.X == 0; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(StructHolder h, Point p) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var x = h.P.X; h.P = p; return h.P.X == x; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M<T>(Box<T> b, T v) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); b.Value = v; var x = 1; return x == 1; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M<T>(Box<T> a, Box<int> b, T v) { Contract.Requires(a != null && b != null); Contract.Ensures(Contract.Result<bool>()); b.Value = 1; a.Value = v; return b.Value == 1; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M<T>(T v) { Contract.Ensures(Contract.Result<bool>()); var b = new ReadOnlyBox<T>(v); return b.Tag == 1; }",
        "Unknown"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(VolatileFlag f) { Contract.Requires(f != null); f.MarkDisposed(); }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public static void M(VolatileFlag f) { f.MarkDisposed(); }", "Refuted")]
    [TestCase("[DoesNotThrow] public static void M(bool v) { VolatileFlag.GlobalDisposed = v; }", "Proven")]
    [TestCase("[DoesNotThrow] public static void M(object v) { VolatileFlag.Shared ??= v; }", "Proven")]
    [TestCase(
        "public static bool M(object v) { Contract.Requires(v != null); Contract.Ensures(Contract.Result<bool>()); VolatileFlag.Shared ??= v; return VolatileFlag.Shared != null; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(VolatileFlag f, object v) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<int>() == 1); f.Plain = 1; VolatileFlag.Shared ??= v; return f.Plain; }",
        "Unknown"
    )]
    [TestCase(
        "[ZeroAllocations] public static void M(VolatileFlag f, bool v) { Contract.Requires(f != null); f.Disposed = v; VolatileFlag.GlobalDisposed = v; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(VolatileFlag f, bool v) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<bool>() == v); return f.MarkAndReturn(v); }",
        "Proven"
    )]
    [TestCase(
        "public static int M(VolatileFlag f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<int>() == 1); f.Plain = 1; f.Disposed = true; return f.Plain; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(VolatileFlag f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<int>() == 1); var a = new int[1]; a[0] = 1; f.Disposed = true; return a[0]; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(VolatileFlag f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<bool>()); f.Disposed = true; return f.Disposed; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(VolatileFlag f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<bool>()); var e = new ExplicitProps(\"ok\", f); return e.Name == \"ok\" && e.Target == f; }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public static ExplicitProps M(VolatileFlag f) { Contract.Requires(f != null); return new ExplicitProps(null, f); }", "Refuted")]
    public async Task FieldAndPropertyAssignmentsVerifySoundly(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var result = await VerifySingleClaimAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static void M(StructHolder h, Point p) { Contract.Requires(h != null); h.P = p; }")]
    [TestCase("[EnforcePure] public static void M(Bucket[] a) { Contract.Requires(a != null && a.Length > 0); a[0].Value.X = 42; }")]
    [TestCase("[EnforcePure] public static void M(CellHolder[] hs) { Contract.Requires(hs != null && hs.Length > 0); hs[0].S.N++; }")]
    [TestCase("[EnforcePure] public static void M(StructHolder[] hs, bool h) { Contract.Requires(hs != null && hs.Length > 0); hs[0].P.X += h ? 1 : 2; }")]
    [TestCase("[EnforcePure] public static void M<T>(Box<T> b, T v) { Contract.Requires(b != null); b.Value = v; }")]
    [TestCase("[EnforcePure] public static void M(VolatileFlag f) { Contract.Requires(f != null); f.Disposed = true; }")]
    [TestCase("[EnforcePure] public static void M() { var f = new VolatileFlag(); f.Disposed = true; }")]
    [TestCase("[EnforcePure] public static void M(bool v) { VolatileFlag.GlobalDisposed = v; }")]
    [TestCase("[EnforcePure] public static void M(object v) { VolatileFlag.Shared ??= v; }")]
    [TestCase("[AllowedCapabilities(SharpProofCapability.None)] public static void M(VolatileFlag f) { Contract.Requires(f != null); f.Disposed = true; }")]
    public async Task ObservableWriteAndSynchronizationEffectsAreNotProvenPure(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await VerifySingleClaimAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Bucket b = default; b.Value.X = 2; b.Value.X += (b.Total = 4); return b.Value.X * 10 + b.Total;", 64, true)]
    [TestCase("Bucket b = default; b.Value.X = 2; b.Value.X += (b.Total = 4); return b.Value.X * 10 + b.Total;", 60, false)]
    [TestCase("var a = new Bucket[2]; int i = 0; a[0].Value.X = 2; a[i++].Value.X += (a[0].Total = 4); return a[0].Value.X * 100 + a[0].Total * 10 + i;", 641, true)]
    [TestCase("var a = new Bucket[2]; int i = 0; a[0].Value.X = 2; a[i++].Value.X += (a[0].Total = 4); return a[0].Value.X * 100 + a[0].Total * 10 + i;", 601, false)]
    [TestCase("var a = new Bucket[1]; int i = 0; try { a[1].Value.X = i++; } catch (System.IndexOutOfRangeException) { return i; } return -1;", 0, true)]
    [TestCase("var a = new Bucket[1]; int i = 0; try { a[1].Value.X = i++; } catch (System.IndexOutOfRangeException) { return i; } return -1;", 1, false)]
    [TestCase("var a = new Bucket[2]; var b = a; a[0].Value.X++; b[0].Value.X += 3; return a[0].Value.X + a[1].Value.X;", 4, true)]
    [TestCase("var a = new Bucket[2]; var b = a; a[0].Value.X++; b[0].Value.X += 3; return a[0].Value.X + a[1].Value.X;", 1, false)]
    [TestCase("var a = new Bucket[1]; var saved = a; a[0].Value.X = 2; a[0].Value.X += (a = new Bucket[3]).Length; return saved[0].Value.X;", 5, true)]
    [TestCase("var a = new Bucket[1]; var saved = a; a[0].Value.X = 2; a[0].Value.X += (a = new Bucket[3]).Length; return saved[0].Value.X;", 2, false)]
    [TestCase("Bucket b = default; bool h = true; b.Value.X = 3; b.Value.X += h ? (b.Value.X = 5) : 1; return b.Value.X;", 8, true)]
    [TestCase("Bucket b = default; bool h = true; b.Value.X = 3; b.Value.X += h ? (b.Value.X = 5) : 1; return b.Value.X;", 10, false)]
    [TestCase("var a = new Bucket[1]; bool h = true; int i = 0; try { a[1].Value.X = h ? i++ : 0; } catch (System.IndexOutOfRangeException) { return i; } return -1;", 0, true)]
    [TestCase("var a = new Bucket[1]; bool h = true; int i = 0; try { a[1].Value.X = h ? i++ : 0; } catch (System.IndexOutOfRangeException) { return i; } return -1;", 1, false)]
    [TestCase("var a = new Bucket[1]; var saved = a; ref int n = ref a[0].Value.X; a = new Bucket[1]; saved[0].Total = 4; n++; return saved[0].Value.X * 10 + saved[0].Total;", 14, true)]
    [TestCase("var a = new Bucket[1]; var saved = a; ref int n = ref a[0].Value.X; a = new Bucket[1]; saved[0].Total = 4; n++; return saved[0].Value.X * 10 + saved[0].Total;", 4, false)]
    [TestCase("var a = new Bucket[1]; ref Bucket b = ref a[0]; b.Value.X = 2; b.Value.X += (a[0].Total = 4); return a[0].Value.X * 10 + b.Total;", 64, true)]
    [TestCase("var a = new Bucket[1]; ref Bucket b = ref a[0]; b.Value.X = 2; b.Value.X += (a[0].Total = 4); return a[0].Value.X * 10 + b.Total;", 60, false)]
    public async Task NestedStructWritesPreserveTheOriginalAddressAndCurrentSiblings(string body, int expected, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);

        var member = "public static int M() { Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body + " }";
        var result = await VerifySingleClaimAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [Test]
    public async Task WritingOneLeafDoesNotInitializeOtherFieldsOfACallerArray()
    {
        var result = await VerifySingleClaimAsync(
            "public static int M(Bucket[] a) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 0); a[0].Value.X = 42; return a[0].Total; }",
            TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("hs[i++].S.N += h ? 1 : 2;", 1, true)]
    [TestCase("hs[i++].S.N += h ? 1 : 2;", 2, false)]
    [TestCase("hs[i++].S.N += 3;", 1, true)]
    [TestCase("hs[i++].S.N += 3;", 0, false)]
    [TestCase("hs[i++].S.N++;", 1, true)]
    [TestCase("hs[i++].S.N++;", 2, false)]
    public async Task StructUpdatesOnIndexedReceiversEvaluateTheIndexOnce(string update, int expected, bool proven)
    {
        ArgumentNullException.ThrowIfNull(update);
        var member = "public static int M(CellHolder[] hs, bool h) { Contract.Requires(hs != null && hs.Length > 0); "
            + "Contract.Ensures(Contract.Result<int>() == " + expected + "); int i = 0; " + update + " return i; }";
        var result = await VerifySingleClaimAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifySingleClaimAsync(string member, CancellationToken cancellationToken)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes;\n" + Types + "\npublic static class Subject { " + member + " }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Subject.M", StringComparison.Ordinal)
            && item.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
