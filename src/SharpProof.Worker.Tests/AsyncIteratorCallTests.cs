using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AsyncIteratorCallTests
{
    private const string Types =
        "using System; using System.Collections.Generic; using System.Threading; using System.Threading.Tasks; using SharpProof.Attributes;\n";

    [TestCase(
        "[EnforcePure] public static async IAsyncEnumerable<int> M(int n) { for (var i = 0; i < n; i++) { await Task.Yield(); yield return i; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static async IAsyncEnumerable<int> M(int[] a) { if (a == null) { throw new ArgumentNullException(nameof(a)); } foreach (var x in a) { yield return x; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static async IAsyncEnumerator<int> M() { yield return 1; yield return 2 / Zero(); } private static int Zero() { return 0; }"
    )]
    [TestCase(
        "[EnforcePure] public static async IAsyncEnumerable<int> M() { s_count++; yield return s_count; } private static int s_count;"
    )]
    [TestCase(
        "[EnforcePure] public static async IAsyncEnumerable<string> M(string s) { yield return s.Length.ToString(System.Globalization.CultureInfo.InvariantCulture); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static async IAsyncEnumerable<int> M(int n, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default) { token.ThrowIfCancellationRequested(); yield return 100 / n; }"
    )]
    [TestCase("[EnforcePure] public static async IAsyncEnumerable<int> M() { throw new InvalidOperationException(); yield break; }")]
    [TestCase(
        "[EnforcePure] public static bool M() { return Items() != null; static async IAsyncEnumerable<int> Items() { count++; await Task.Yield(); yield return count; } } private static int count;"
    )]
    [TestCase(
        "[DoesNotThrow] public static IAsyncEnumerable<int> M(int n) { return Items(n); static async IAsyncEnumerable<int> Items(int x) { await Task.Yield(); yield return 1 / x; } }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); int n = 0; _ = Items(n++); return n == 1; static async IAsyncEnumerator<int> Items(int x) { await Task.Yield(); yield return x; } }"
    )]
    [TestCase(
        "[EnforcePure] public static bool M() { return Items(1) != null; } private static async IAsyncEnumerable<int> Items(int n) { yield return n; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static object M() { return Items(); } private static async IAsyncEnumerable<int> Items() { yield return 1; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static IAsyncEnumerable<int> M(Source source) { Contract.Requires(source != null); return source.Items(); } "
            + "public sealed class Source { public async IAsyncEnumerable<int> Items() { await Task.Yield(); throw new InvalidOperationException(); yield break; } }"
    )]
    public async Task AsyncIteratorCallsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static async IAsyncEnumerable<int> M() { yield break; }")]
    [TestCase("[ZeroAllocations] public static async IAsyncEnumerator<int> M() { await Task.Yield(); yield return 1; }")]
    [TestCase(
        "[ZeroAllocations] public static IAsyncEnumerable<int> M() { return Items(); static async IAsyncEnumerable<int> Items() { yield break; } }"
    )]
    public async Task AsyncIteratorAllocationsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static async IAsyncEnumerable<int> M(int n) { Contract.Requires(n > 0); yield return n; }")]
    [TestCase(
        "[DoesNotThrow] public static async Task<int> M() { await foreach (var x in Items()) { return x; } return 0; } private static async IAsyncEnumerable<int> Items() { yield return 1; }"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M() { await foreach (var x in Items()) { return x; } return 0; static async IAsyncEnumerable<int> Items() { count++; await Task.Yield(); yield return count; } } private static int count;"
    )]
    [TestCase(
        "[EnforcePure] public static async Task M() { await Items(); } private static async IAsyncEnumerable<int> Items() { yield return 1; } "
            + "private static int count; public static System.Runtime.CompilerServices.TaskAwaiter GetAwaiter(this IAsyncEnumerable<int> items) "
            + "{ count++; return Task.CompletedTask.GetAwaiter(); }"
    )]
    public async Task AsyncIteratorEnumerationAndCallsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task InstanceAsyncIteratorDoesNotRunItsBody()
    {
        var result = await ResultAsync(
            "private int _count; [EnforcePure, DoesNotThrow] public async IAsyncEnumerable<int> M() { _count++; await Task.Yield(); yield return _count; }",
            isStatic: false,
            claimCount: 2
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "[DoesNotThrow] public static IAsyncEnumerable<int> M(int n) => Items(10 / n); "
            + "private static async IAsyncEnumerable<int> Items(int x) { await Task.Yield(); yield return x; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static IAsyncEnumerable<int> M(Source source) => source.Items(); "
            + "public sealed class Source { public async IAsyncEnumerable<int> Items() { await Task.Yield(); yield return 1; } }"
    )]
    public async Task IteratorCreationStillEvaluatesTheArgumentsAndReceiver(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, bool isStatic = true, int claimCount = 1)
    {
        ArgumentNullException.ThrowIfNull(member);
        var type = isStatic ? "public static class C { " : "public sealed class C { ";
        using var project = await ShadowTestProject.CreateAsync(Types + type + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claims = response
            .Manifest.Claims.Where(static claim =>
                claim.CallableId.Contains("C.M", StringComparison.Ordinal)
                && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
            )
            .ToArray();
        Assert.That(claims, Has.Length.EqualTo(claimCount));
        var results = claims.Select(claim => response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId)).ToArray();
        Assert.That(
            results.Select(static result => result.Outcome).Distinct().Count(),
            Is.EqualTo(1),
            string.Join("; ", results.Select(static result => result.Outcome + ": " + result.Reason))
        );
        return results[0];
    }
}
