using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A synchronous class method that returns the task of its own async local
// function, directly and with no other work, runs that call as an unknown call.
// The body runs until its first suspension before the owner returns, and
// later continues beside the owner, so it may write anything it captures,
// any heap location and any field, and may fault its task. The owner never
// reads the captured storage afterwards, but a postcondition is evaluated on
// return and must not rest on a value the local function could have replaced.
[TestFixture]
public sealed class AsyncLocalFunctionReturnTests
{
    private const string Types = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public sealed class Box { public int F; public int[] Items = new int[1]; }
        """;

    // The local function replaces captured storage or changes the heap, so
    // nothing read before the call, or its facts, holds on return.
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); return Core(); async Task<int> Core() { await Task.Yield(); a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null && a.Length == 3); Contract.Ensures(a.Length == 3); return Core(); async Task<int> Core() { a = new int[1]; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null && a.Length > 0 && a[0] == 0); Contract.Ensures(a[0] == 0); return Core(); async Task<int> Core() { a[0] = 1; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(Box b) { Contract.Requires(b != null && b.F == 0); Contract.Ensures(b.F == 0); return Core(); async Task<int> Core() { b.F = 1; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(Box b) { Contract.Requires(b != null && b.Items != null); Contract.Ensures(b.Items != null); return Core(); async Task<int> Core() { b.Items = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(Box b, Box c) { Contract.Requires(b != null && c != null && b != c); Contract.Ensures(b != c); return Core(); async Task<int> Core() { b = c; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int n) { Contract.Requires(n == 0); Contract.Ensures(n == 0); return Core(); async Task<int> Core() { n++; return n; } }"
    )]
    [TestCase(
        "public static Task<int> M(Box b, int n) { Contract.Requires(b != null && n == 0); Contract.Ensures(n == 0); return Core(); async Task<int> Core() { n = b.F + 1; return n; } }"
    )]
    [TestCase(
        "public Task<int> M(int n) { Contract.Requires(F == 0); Contract.Ensures(F == 0); return Core(); async Task<int> Core() { F = n; return n; } } public int F;"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); if (a == null) throw new System.ArgumentNullException(); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase("[EnforcePure] public static Task<int> M(Box b) { return Core(); async Task<int> Core() { b.F = 1; return 1; } }")]
    [TestCase("[EnforcePure] public static Task<int> M(int[] a) { return Core(); async Task<int> Core() { a = null; return 1; } }")]
    [TestCase("[ZeroAllocations] public static Task<int> M(int[] a) { return Core(); async Task<int> Core() { a = null; return 1; } }")]
    [TestCase("[DoesNotThrow] public static Task<int> M(int[] a) { return Core(); async Task<int> Core() { a = null; return a.Length; } }")]
    // Work before the call establishes facts that the call may then undo.
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(a[0] == 5); a[0] = 5; return Core(); async Task<int> Core() { a[0] = 1; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int n) { Contract.Ensures(n == 5); n = 5; return Core(); async Task<int> Core() { n++; return n; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Ensures(a != null); a = new int[1]; return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(Box b) { Contract.Requires(b != null); Contract.Ensures(b.F == 3); if (b.F == 0) { b.F = 3; } return Core(); async Task<int> Core() { b.F = 4; return 1; } }"
    )]
    [TestCase(
        "public Task<int> M(int n) { Contract.Ensures(F == n); F = n; return Core(); async Task<int> Core() { F = 0; return n; } } public int F;"
    )]
    public async Task ARemainingFactAboutWhatTheLocalFunctionMayChangeIsNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A fact the local function cannot change stays proven when the call is
    // an unknown call, though its captures include a reference.
    [TestCase(
        "public static Task<int> M(int[] a, int n) { Contract.Requires(n > 0); Contract.Ensures(n > 0); return Core(); async Task<int> Core() { a = null; await Task.Yield(); return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a, int[] b) { Contract.Requires(b != null); Contract.Ensures(b != null); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a, int n) { Contract.Requires(n > 0); Contract.Ensures(n > 0); if (a == null) throw new System.ArgumentNullException(); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Ensures(true); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    // Plain work before the call, even a write, leaves other facts alone.
    [TestCase(
        "public static Task<int> M(int[] a, int n) { Contract.Requires(n > 0); Contract.Ensures(n > 0); a[0]++; return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a, int[] b) { Contract.Requires(b != null); Contract.Ensures(b != null); var k = a.Length; if (k > 1) { a[1] = k; } return Core(); async Task<int> Core() { a = null; return k; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a, int n) { Contract.Requires(n > 0); Contract.Ensures(n > 0); if (a.Length == 0) return Task.FromResult(0); return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    public async Task AFactItCannotChangeIsStillProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The same calls in a shape the direct return does not cover keep their
    // earlier handling, a refusal where a captured reference is written.
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); var task = Core(); return task; async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); try { return Core(); } finally { a = null; } async Task<int> Core() { return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); var task = Core(); return Task.FromResult(a.Length + task.Id); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); a[0]++; var task = Core(); return task; async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); System.Func<Task<int>> run = Core; a[0]++; return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Requires(a != null); Contract.Ensures(a != null); try { a[0]++; } finally { a[0]--; } return Core(); async Task<int> Core() { a = null; return 1; } }"
    )]
    public async Task OtherUsesOfTheTaskAreNotAdmitted(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A precondition on the local function is never checked against its call.
    [TestCase(
        "public static Task<int> M(int[] a) { Contract.Ensures(true); return Core(); async Task<int> Core() { Contract.Requires(a != null); a = null; return 1; } }"
    )]
    public async Task APreconditionOfTheLocalFunctionIsNotAssumed(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic sealed class C { " + member + " }\n");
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
