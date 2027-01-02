using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class DeconstructionAssignmentTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public static class Globals { public static int Count; public static (int, int) Counted() { Count++; return (1, 2); } "
        + "public static (int, int) Fails() { throw new System.InvalidOperationException(); } "
        + "public static (int, int) Divide(int i) => (1 / i, 2); "
        + "public static (int, string) Pair(int x) => (x, \"s\"); } public sealed class Box { public int V; } public class Open { }\n";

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
        "public static int M(int key) { Contract.Ensures(Contract.Result<int>() == 1); int count = 0; var (a, b, c, d, e, f, g, _) = (key, 1, 2, 3, 4, 5, 6, count++); return count; }"
    )]
    [TestCase(
        "public static int M((int, (int, int)) row, int key) { Contract.Ensures(Contract.Result<int>() == key); var (id, (_, value)) = row; return key; }"
    )]
    [TestCase(
        "public static int M(int[] a) { Contract.Requires(a != null && a.Length > 1); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; (a[i++], a[1]) = (a[1], a[0]); return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); int i = 0; (a[i], a[1]) = (i = -1, 2); }"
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

    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 5); int a = 5; string b; (a, b) = Globals.Pair(x); return a; }"
    )]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var (a, b) = Globals.Pair(x); return a; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); int a = 1, b = 2; (a, b) = (b, a); return a; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 2); int a = 1, b = 2; (a, b) = (b, a); return b; }")]
    [TestCase(
        "public static int M(int key) { Contract.Ensures(Contract.Result<int>() == 1); int value = 1; (_, (_, value)) = (key, (1, 2)); return value; }"
    )]
    [TestCase(
        "public static int M((int, (int, int)) row) { Contract.Ensures(Contract.Result<int>() == 1); int value = 1; (_, (_, value)) = row; return value; }"
    )]
    [TestCase(
        "public readonly struct Color { public static implicit operator int(Color value) => throw new System.InvalidOperationException(); } "
            + "[DoesNotThrow] public static void M(Color color) { (int id, (int _, int code)) = (1, (color, 2)); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; var (a, b) = Globals.Counted(); return Globals.Count - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { var (a, b) = Globals.Fails(); return x; }")]
    [TestCase("[EnforcePure] public static int M(int x) { var (a, b) = Globals.Counted(); return x; }")]
    [TestCase("[EnforcePure] public static void M(int[] a) { Contract.Requires(a != null && a.Length > 1); (a[0], a[1]) = (a[1], a[0]); }")]
    [TestCase("[EnforcePure] public static void M(int[] a, int i) { Contract.Requires(a != null && a.Length > 0); (a[0], i) = (1, 2); }")]
    [TestCase("int x; [EnforcePure] public void M(int[] a) { Contract.Requires(a != null && a.Length > 0); (x, a[0]) = (1, 2); }")]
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

    private const string Missing = "Contract.Requires(a == null && i == 0); int k; try { ";
    private const string Empty = "Contract.Requires(a != null && a.Length == 0 && i == 0); int k; try { ";
    private const string Handlers = " return 0; } catch (System.DivideByZeroException) { return 1; } "
        + "catch (System.NullReferenceException) { return 2; } catch (System.IndexOutOfRangeException) { return 3; }";

    [TestCase("M(int[] a, int i)", Missing + "(a[0], a[1]) = (1 / i, 2);" + Handlers, 2, 1)]
    [TestCase("M(int[] a, int i)", Empty + "(a[0], a[1]) = (1 / i, 2);" + Handlers, 3, 1)]
    [TestCase("M(int[] a, int i)", Missing + "(k, a[1]) = (1 / i, 2);" + Handlers, 2, 1)]
    [TestCase("M(string[] a, int i)", Missing + "(a[0], k) = (\"x\", 1 / i);" + Handlers, 2, 1)]
    [TestCase("M(int[] a, int i)", Missing + "(a[0], k) = Globals.Divide(i);" + Handlers, 2, 1)]
    [TestCase("M(int[] a, int[] b, int i)", "Contract.Requires(a == null && b != null && i == 0); int k; try { (a[0], b[1 / i]) = (1, 2);" + Handlers, 2, 1)]
    [TestCase("M(Open[] a, Open v, int i)", Missing + "(a[0], k) = (v, 1 / i);" + Handlers, 1, 2)]
    [TestCase("M(Open[] a, Open v, int i)", Empty + "(a[0], k) = (v, 1 / i);" + Handlers, 1, 2)]
    [TestCase("M<T>(T[] a, T v, int i)", Missing + "(a[0], k) = (v, 1 / i);" + Handlers, 1, 2)]
    [TestCase("M(int[] a, Box b)", "Contract.Requires(a == null && b != null); b.V = 0; int k; try { (a[0], k) = (b.V = 1, 2); } catch (System.NullReferenceException) { } return b.V;", 0, 1)]
    [TestCase("M(int key)", "int count = 0; var (id, (_, value)) = (key, (count++, 2)); return count;", 1, 0)]
    [TestCase("M(int id)", "(id, _, _, _, _, _, _, id) = (1, 2, 3, 4, 5, 6, 7, 8); return id;", 8, 1)]
    [TestCase("M()", "int[] a = new int[0], b = null; int i = 0; try { (a[i], b[i]) = (b[i], a[i]); } "
        + "catch (System.IndexOutOfRangeException) { return 1; } catch (System.NullReferenceException) { return 2; } return 0;", 1, 2)]
    [TestCase("M()", "var a = new int[1]; int i = 0, j = 1; try { (a[i], a[j]) = (i = 2, j = 3); } "
        + "catch (System.IndexOutOfRangeException) { return a[0] * 100 + i * 10 + j; } return -1;", 1, 223)]
    [TestCase("M()", "var a = new int[2]; int i = 0; (a[i++], a[i]) = (i = 2, 3); return a[0] * 100 + a[1] * 10 + i;", 232, 322)]
    [TestCase("M()", "var a = new int[1]; int i = 0; (a[i], i) = (i = 2, 3); return a[0] * 10 + i;", 23, 22)]
    [TestCase("M()", "var a = new int[1]; var b = a; (a[0], b[0]) = (1, 2); return a[0];", 2, 1)]
    public async Task TupleTargetsAreBoundBeforeValuesAndStoredInOrder(string signature, string body, int expected, int incorrect)
    {
        var start = "public static int " + signature + " { Contract.Ensures(Contract.Result<int>() == ";
        var end = "); " + body + " }";
        var valid = await ResultAsync(start + expected + end);
        var invalid = await ResultAsync(start + incorrect + end);
        Assert.That(valid.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), valid.Reason.ToString());
        Assert.That(invalid.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), invalid.Reason.ToString());
    }

    [TestCase("M(int[] a, int i)", "a == null", "(a[0], a[1]) = (1 / i, 2);", "NullReferenceException", "DivideByZeroException")]
    [TestCase("M(int[] a, int i)", "a != null && a.Length == 0", "(a[0], a[1]) = (1 / i, 2);", "IndexOutOfRangeException", "DivideByZeroException")]
    [TestCase("M(Open[] a, Open v, int i)", "a == null", "(a[0], i) = (v, 1 / i);", "DivideByZeroException", "NullReferenceException")]
    [TestCase("M(Open[] a, Open v, int i)", "a == null", "int k; (a[0], k) = (v, 1 / i);", "DivideByZeroException", "NullReferenceException")]
    [TestCase("M<T>(T[] a, T v, int i)", "a == null", "(a[0], i) = (v, 1 / i);", "DivideByZeroException", "NullReferenceException")]
    public async Task AllowedExceptionsFollowTheFirstFault(string signature, string state, string assignment, string allowed, string forbidden)
    {
        var body = $"))] public static void {signature} {{ Contract.Requires({state} && i == 0); {assignment} }}";
        var valid = await ResultAsync("[AllowedExceptions(typeof(System." + allowed + body);
        var invalid = await ResultAsync("[AllowedExceptions(typeof(System." + forbidden + body);
        Assert.That(valid.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), valid.Reason.ToString());
        Assert.That(invalid.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), invalid.Reason.ToString());
    }

    [TestCase("M()", "int a = 1, b = 2; (a, b) = (b, a); return a * 10 + b;", 21, 12)]
    [TestCase("M(int x)", "Contract.Requires(x == 7); int a = x, b = 3; (a, b) = (b, a); return a;", 3, 7)]
    [TestCase("M(int x)", "Contract.Requires(x == 7); int a = x, b = 3; (a, b) = (b, a); return b;", 7, 3)]
    public async Task LiteralLocalTargetsProveTheStoredValues(string signature, string body, int expected, int incorrect)
    {
        var start = "public static int " + signature + " { Contract.Ensures(Contract.Result<int>() == ";
        var end = "); " + body + " }";
        var valid = await ResultAsync(start + expected + end);
        var invalid = await ResultAsync(start + incorrect + end);
        Assert.That(valid.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), valid.Reason.ToString());
        Assert.That(invalid.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), invalid.Reason.ToString());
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
