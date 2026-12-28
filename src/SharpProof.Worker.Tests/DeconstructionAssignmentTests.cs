using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `var (a, b) = value` of a framework tuple evaluates the value and gives each local an unknown value of its
// type. A claim that does not depend on those values is proven; a value the deconstruction overwrote is not kept,
// a swap proves nothing about the swapped values, and the value's own effects and faults stay.
[TestFixture]
public sealed class DeconstructionAssignmentTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public static class Globals { public static int Count; public static (int, int) Counted() { Count++; return (1, 2); } "
        + "public static (int, int) Fails() { throw new System.InvalidOperationException(); } "
        + "public static (int, string) Pair(int x) => (x, \"s\"); }\n";

    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var (a, b) = Globals.Pair(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var (_, b) = Globals.Pair(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); int a; string b; (a, b) = Globals.Pair(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var (q, r) = System.Math.DivRem(x, 7); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); int a = 1, b = 2; (a, b) = (b, a); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length > 1); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; (a[i++], a[1]) = (a[1], a[0]); return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); int i = 0; (a[i], a[1]) = (i = -1, 2); }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.DivideByZeroException))] public static void M(int[] a, int i) { Contract.Requires(a == null && i == 0); (a[0], a[1]) = (1 / i, 2); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); int i = 0; (a[i], i) = (2, -1); }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); (a[0], _) = (1, a = null); }")]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int x = 0; (a[0], _) = (2, x++); return x; }"
    )]
    [TestCase("int x, y; public int M() { Contract.Ensures(Contract.Result<int>() == 2); x = 1; y = 2; (x, y) = (y, x); return x; }")]
    [TestCase("int x, y; public int M() { Contract.Ensures(Contract.Result<int>() == 1); x = 1; y = 2; (x, y) = (y, x); return y; }")]
    [TestCase("int x; public int M() { Contract.Ensures(Contract.Result<int>() == 2); (x, x) = (1, 2); return x; }")]
    [TestCase(
        "int x; public int M(int n) { Contract.Requires(n == 2); Contract.Ensures(Contract.Result<int>() == 3); (x, n) = (n + 1, n + 2); return x; }"
    )]
    [TestCase("int x; public int M() { Contract.Ensures(Contract.Result<int>() == 2); x = 2; int y; (x, y) = (1, x); return y; }")]
    [TestCase(
        "int X { get; set; } int Y { get; set; } public int M() { Contract.Ensures(Contract.Result<int>() == 2); X = 1; Y = 2; (X, Y) = (Y, X); return X; }"
    )]
    [TestCase(
        "int X { get; set; } int Y { get; set; } public int M() { Contract.Ensures(Contract.Result<int>() == 1); X = 1; Y = 2; (X, Y) = (Y, X); return Y; }"
    )]
    public async Task AClaimThatDoesNotDependOnTheElementsIsProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A local that the deconstruction overwrote is not kept, the elements are unknown, a swap proves nothing about
    // the swapped values, and the tuple's own effects and faults stay.
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 5); int a = 5; string b; (a, b) = Globals.Pair(x); return a; }"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var (a, b) = Globals.Pair(x); return a; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); int a = 1, b = 2; (a, b) = (b, a); return a; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 2); int a = 1, b = 2; (a, b) = (b, a); return b; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; var (a, b) = Globals.Counted(); return Globals.Count - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { var (a, b) = Globals.Fails(); return x; }")]
    [TestCase("[EnforcePure] public static int M(int x) { var (a, b) = Globals.Counted(); return x; }")]
    [TestCase("[EnforcePure] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); (a[0], a[1]) = (a[1], a[0]); }")]
    [TestCase("[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 0); (a[0], a[1]) = (1, 2); }")]
    [TestCase(
        "[EnforcePure] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 0); (a[0], _) = Globals.Counted(); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 0); (a[0], _) = Globals.Fails(); }"
    )]
    [TestCase("int x, y; [EnforcePure] public void M() { (x, y) = (1, 2); }")]
    [TestCase("int x, y; [DoesNotThrow] public void M() { (x, y) = Globals.Fails(); }")]
    [TestCase("int x; [EnforcePure] public void M() { (x, _) = Globals.Counted(); }")]
    [TestCase("int X { get; set; } int Y { get; set; } [EnforcePure] public void M() { (X, Y) = (1, 2); }")]
    public async Task TheDeconstructionProvesNothingAboutWhatItWritesOrRuns(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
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
