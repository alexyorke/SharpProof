using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CapturedIndexerStoreTests
{
    private const string Types = "using SharpProof.Attributes;\n" + "using System.Collections.Generic;\n";

    [TestCase(
        "int at; public int this[int i] { get => at; set => at = value * 10 + i; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 13 : 23)); int i = 3; this[i] = a ? 1 : 2; return at; }"
    )]
    [TestCase(
        "public int M(Dictionary<int, int> d, bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 2 : 1)); int i = 0; d[i++] = a && i++ == 1 ? 1 : 2; return i; }"
    )]
    [TestCase(
        "public int M(string[] a, bool select) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == (select ? 2 : 1)); int i = 0; a[i++] = select && i++ == 1 ? \"a\" : \"b\"; return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(string[] a, bool select) { Contract.Requires(a != null && a.Length > 0); int i = 0; a[i] = select && (i = -1) == -1 ? \"a\" : \"b\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(string[] a, bool select) { Contract.Requires(a != null && a.Length > 0); a[0] = select && (a = null) == null ? \"a\" : \"b\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(C[] a, C x, C y) { Contract.Requires(a != null && a.Length > 0); a[0] = x ?? y; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(C[] a, C x, bool select) { Contract.Requires(a != null && a.Length > 0); a[0] = select && (a = null) == null ? x : null; }"
    )]
    [TestCase(
        "public int M(C[] a, C x, C y) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] = x ?? y; return i; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public void M(string[] a, int n) { Contract.Requires(a == null && n == 0); a[0] = 1 / n > 0 ? \"a\" : \"b\"; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public void M(string[] a, int n) { Contract.Requires(a != null && a.Length == 0 && n == 0); a[0] = 1 / n > 0 ? \"a\" : \"b\"; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public void M(int[] a, int n) { Contract.Requires(a == null && n == 0); a[0] = 1 / n > 0 ? 1 : 2; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public void M(byte[] a, int n) { Contract.Requires(a != null && a.Length == 0 && n == 0); a[0] = 1 / n > 0 ? (byte)1 : (byte)2; }"
    )]
    [TestCase(
        "public int M(int[] a, bool h) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == (h ? 2 : 1)); int i = 0; a[i++] = h && i++ == 1 ? 1 : 2; return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(byte[] a, bool h) { Contract.Requires(a != null && a.Length > 0); a[0] = h && (a = null) == null ? (byte)1 : (byte)2; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(double[] a, bool h) { Contract.Requires(a != null && a.Length > 0); a[0] = h && (a = null) == null ? 1.0 : 2.0; }"
    )]
    [TestCase(
        "public int M(long[] a, bool h) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == (h ? 2 : 1)); int i = 0; a[i++] = h && i++ == 1 ? 1L : 2L; return i; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public void M(double[] a, int n) { Contract.Requires(a == null && n == 0); a[0] = 1 / n > 0 ? 1.0 : 2.0; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.NullReferenceException))] public void M(double[][] a, int n) { Contract.Requires(a == null && n == 0); a[0][0] = 1 / n > 0 ? 1.0 : 2.0; }"
    )]
    public async Task AnIndexerStoreWithABranchingValueIsStoredAfterTheBranches(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public int M(object[] a, object item) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= item; return i; }",
        true
    )]
    [TestCase(
        "[DoesNotThrow] public void M(object[] a, object item) { Contract.Requires(a != null && a.Length > 0); a[0] ??= item; }",
        false
    )]
    public async Task ConditionalCovariantStoresKeepTheOriginalIndexAndMismatchFault(string member, bool proven)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(
        "public int F; public int M(Dictionary<int, int> d, bool a) { Contract.Ensures(Contract.Result<int>() == 1); F = 1; d[0] = a ? 1 : 2; return F; }"
    )]
    [TestCase(
        "int at; public int this[int i] { get => at; set => at = value; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == 1); this[0] = a ? 1 : 2; return at; }"
    )]
    [TestCase("[DoesNotThrow] public void M(Dictionary<int, int> d, bool a) { d[0] = a ? 1 : 2; }")]
    [TestCase("[EnforcePure] public void M(Dictionary<int, int> d, bool a) { d[0] = a ? 1 : 2; }")]
    [TestCase(
        "[EnforcePure] public void M(string[] a, bool x) { Contract.Requires(a != null && a.Length > 0); a[0] = x ? \"a\" : \"b\"; }"
    )]
    [TestCase("[DoesNotThrow] public void M(string[] a, bool x) { a[0] = x ? \"a\" : \"b\"; }")]
    [TestCase("[DoesNotThrow] public void M(C[] a, C x, C y) { a[0] = x ?? y; }")]
    [TestCase("[EnforcePure] public void M(C[] a, C x, C y) { Contract.Requires(a != null && a.Length > 0); a[0] = x ?? y; }")]
    [TestCase(
        "[DoesNotThrow] public void M(object[] a, object x, object y) { Contract.Requires(a != null && a.Length > 0); a[0] = x ?? y; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(object[][] a, object[] x, object[] y) { Contract.Requires(a != null && a.Length > 0); a[0] = x ?? y; }"
    )]
    [TestCase(
        "[EnforcePure] public void M(byte[] a, bool x) { Contract.Requires(a != null && a.Length > 0); a[0] = x ? (byte)1 : (byte)2; }"
    )]
    [TestCase("[DoesNotThrow] public void M(int[] a, bool x) { a[0] = x ? 1 : 2; }")]
    [TestCase("[DoesNotThrow] public void M(double[][] a, bool x) { a[0][0] = x ? 1.0 : 2.0; }")]
    [TestCase("[EnforcePure] public void M(long[] a, bool x) { a[0] = x ? 1L : 2L; }")]
    public async Task AnIndexerStoreWithABranchingValueIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("string[] a, bool x", "a[0] = x ? \"a\" : \"b\";")]
    [TestCase("string[] a, string x", "int i = 0; a[i++] = x ?? \"b\";")]
    [TestCase("C[] a, C x", "a[0] = x;")]
    public async Task AReferenceStorePreservesIndependentScalarCells(string parameters, string store)
    {
        var result = await ResultAsync(
            $"public int M({parameters}, int[] b) {{ "
            + "Contract.Requires(a != null && a.Length > 0 && b != null && b.Length > 0); "
            + "Contract.Ensures(Contract.Result<int>() == 7); "
            + $"b[0] = 7; {store} return b[0]; }}"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("b == c ? 8 : 7", true)]
    [TestCase("7", false)]
    public async Task AReferenceStorePreservesScalarAliasing(string expected, bool proven)
    {
        var result = await ResultAsync(
            "public int M(string[] a, int[] b, int[] c, bool x) { "
            + "Contract.Requires(a != null && a.Length > 0 && b != null && b.Length > 0 && c != null && c.Length > 0); "
            + $"Contract.Ensures(Contract.Result<int>() == ({expected})); "
            + "b[0] = 7; c[0] = 8; a[0] = x ? \"a\" : \"b\"; return b[0]; }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
