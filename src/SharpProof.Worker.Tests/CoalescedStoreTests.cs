using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `a.P ??= b` reads the property once, and stores b only when the value read was null. Its receiver is evaluated once, before the
// read, and the right-hand side runs only when the read value was null.
[TestFixture]
public sealed class CoalescedStoreTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public static class Helpers {\n"
        + "  public static object Make(object o) { return o.GetHashCode() > 0 ? o : new object(); }\n"
        + "}\n"
        + "public sealed class Box {\n"
        + "  public object? O { get; set; } public object? F; public Box? Next { get; set; }\n"
        + "  object? held; public object? W { get => held; set => held = value; }\n"
        + "}\n"
        + "public struct Sv { public object? O { get; set; } }\n";

    // The target holds a value afterwards, the one it had or the one stored.
    [TestCase(
        "public string M(string[] a, int i, string x) { Contract.Requires(a != null && i >= 0 && i < a.Length && x != null); Contract.Ensures(Contract.Result<string>() != null); return a[i] ??= x; }"
    )]
    [TestCase(
        "public Box M(Box[] a, int i, Box x) { Contract.Requires(a != null && i >= 0 && i < a.Length && x != null); Contract.Ensures(Contract.Result<Box>() != null); return a[i] ??= x; }"
    )]
    [TestCase(
        "public I M(I[] a, int i, I x) { Contract.Requires(a != null && i >= 0 && i < a.Length && x != null); Contract.Ensures(Contract.Result<I>() != null); return a[i] ??= x; } public interface I { }"
    )]
    [TestCase(
        "public int M(I[] a, I x) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= x; return i; } public interface I { }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(int?[] a, int i) { Contract.Requires(a != null && i >= 0 && i < a.Length); a[i] ??= (i = -1); }"
    )]
    [TestCase(
        "public int M(int?[] a, int x) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= x; return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(int?[] a, int x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= (a = null) == null ? x : 0; }"
    )]
    [TestCase(
        "public int M<T>(T[] a, T x) where T : class { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= x; return i; }"
    )]
    [TestCase(
        "public int M(Box[] a, Box x) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= x; return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box[] a, Box x) { Contract.Requires(a != null && a.Length > 0); int i = 0; a[i] ??= (i = -1) == -1 ? x : null; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box[] a, Box x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= (a = null) == null ? x : null; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.NullReferenceException))] public void M(Box[] a, int i) { Contract.Requires(a == null && i == 0); a[i] ??= 1 / i == 1 ? new Box() : null; }"
    )]
    [TestCase(
        "public int M(string[] a, string x) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; a[i++] ??= x; return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(string[] a, string x) { Contract.Requires(a != null && a.Length > 0); int i = 0; a[i] ??= (i = -1) == -1 ? x : null; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(string[] a, string x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= (a = null) == null ? x : null; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.NullReferenceException))] public void M(string[] a, int i) { Contract.Requires(a == null && i == 0); a[i] ??= (1 / i).ToString(); }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(System.IndexOutOfRangeException))] public void M(string[] a, int i) { Contract.Requires(a != null && i == -1); a[i] ??= (1 / (i + 1)).ToString(); }"
    )]
    [TestCase(
        "public object M(Box b, object x) { Contract.Requires(b != null && x != null); Contract.Ensures(Contract.Result<object>() != null); b.O ??= x; return b.O; }"
    )]
    [TestCase(
        "public object M(Box b, object x) { Contract.Requires(b != null && x != null); Contract.Ensures(Contract.Result<object>() != null); b.F ??= x; return b.F; }"
    )]
    [TestCase(
        "public object M(Box b, object x) { Contract.Requires(b != null && x != null); Contract.Ensures(Contract.Result<object>() != null); b.W ??= x; return b.W; }"
    )]
    // The value of the expression is the target's.
    [TestCase(
        "public object M(Box b, object x) { Contract.Requires(b != null && x != null); Contract.Ensures(Contract.Result<object>() != null); return b.O ??= x; }"
    )]
    // The stored value is the one given when the target was null.
    [TestCase(
        "public bool M(Box b, object x) { Contract.Requires(b != null && x != null && b.O == null); Contract.Ensures(Contract.Result<bool>()); b.O ??= x; return b.O == x; }"
    )]
    [TestCase(
        "public bool M(Box b, object x) { Contract.Requires(b != null && x != null && b.F == null); Contract.Ensures(Contract.Result<bool>()); b.F ??= x; return b.F == x; }"
    )]
    // A target that held a value keeps it.
    [TestCase(
        "public bool M(Box b, object x) { Contract.Requires(b != null && x != null && b.O != null); Contract.Ensures(Contract.Result<bool>()); var old = b.O; b.O ??= x; return b.O == old; }"
    )]
    // The right-hand side runs only when the target was null, and once.
    [TestCase(
        "public int M(Box b, object x) { Contract.Requires(b != null && x != null && b.O != null); Contract.Ensures(Contract.Result<int>() == 0); int i = 0; b.O ??= (i++ == 0 ? x : x); return i; }"
    )]
    [TestCase(
        "public int M(Box b, object x) { Contract.Requires(b != null && x != null && b.O == null); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; b.O ??= (i++ == 0 ? x : x); return i; }"
    )]
    // A null receiver faults at the read, before the right-hand side runs.
    [TestCase(
        "public int M(Box? b, object x) { Contract.Requires(b == null); Contract.Ensures(Contract.Result<int>() == 0); int i = 0; try { b!.O ??= (i++ == 0 ? x : x); } catch (System.Exception) { } return i; }"
    )]
    // The receiver is the object the variable named when the statement began, which can be stored to even when the
    // right-hand side leaves the variable null.
    [TestCase(
        "[DoesNotThrow] public void M(Box a, Box c, object x) { Contract.Requires(a != null); var p = a; p.O ??= ((p = c) != null ? x : x); }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box a, Box c, object x) { Contract.Requires(a != null); var p = a; p.F ??= ((p = c) != null ? x : x); }"
    )]
    [TestCase(
        "public bool M(Box a, Box c, object x) { Contract.Requires(a != null && c != null && a != c && x != null && a.O == null && c.O == null); Contract.Ensures(Contract.Result<bool>()); var p = a; p.O ??= ((p = c) != null ? x : x); return a.O == x && c.O == null; }"
    )]
    // A receiver that is a call runs once, before the read.
    [TestCase(
        "static Box Same(Box b) { return b; } public bool M(Box b, object x) { Contract.Requires(b != null && x != null && b.O == null); Contract.Ensures(Contract.Result<bool>()); Same(b).O ??= x; return b.O == x; }"
    )]
    // A property of this.
    [TestCase(
        "public object? O { get; set; } public object M(object x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<object>() != null); O ??= x; return O!; }"
    )]
    public async Task ACoalescedStoreStoresOnlyWhenTheTargetWasNull(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // What the right-hand side calls is unknown, so the stored value is too.
    [TestCase(
        "public bool M(Box b, object o) { Contract.Requires(b != null && o != null && b.O == null); Contract.Ensures(Contract.Result<bool>() == false); b.O ??= Helpers.Make(o); return b.O == o; }"
    )]
    // The value read back is the one stored or kept, not another.
    [TestCase(
        "public bool M(Box b, object x, object y) { Contract.Requires(b != null && x != null && y != null && b.O == null); Contract.Ensures(Contract.Result<bool>()); b.O ??= x; return b.O == y; }"
    )]
    [TestCase(
        "public bool M(Box b, object x) { Contract.Requires(b != null && x != null && b.O != null); Contract.Ensures(Contract.Result<bool>()); b.O ??= x; return b.O == x; }"
    )]
    // The right-hand side ran, so the counter moved.
    [TestCase(
        "public int M(Box b, object x) { Contract.Requires(b != null && x != null && b.O == null); Contract.Ensures(Contract.Result<int>() == 0); int i = 0; b.O ??= (i++ == 0 ? x : x); return i; }"
    )]
    // A store to a copy of a struct is not the store to the variable.
    [TestCase(
        "public bool M(object x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.O ??= x; return s.O == x; }"
    )]
    // A receiver that may be null can throw.
    [TestCase("[DoesNotThrow] public void M(string[] a, string x) { a[0] ??= x; }")]
    [TestCase(
        "[DoesNotThrow] public void M(HelpersBase[] a, HelpersBase x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; } public class HelpersBase { }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(I[] a, I x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; } public interface I { }"
    )]
    [TestCase(
        "[EnforcePure] public void M(I[] a, I x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; } public interface I { }"
    )]
    [TestCase("[EnforcePure] public void M(int?[] a, int x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; }")]
    [TestCase("[DoesNotThrow] public void M(int?[] a, int x) { Contract.Requires(a != null); a[0] ??= x; }")]
    [TestCase("[DoesNotThrow] public void M<T>(T[] a, T x) where T : class { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; }")]
    [TestCase("[EnforcePure] public void M<T>(T[] a, T x) where T : class { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; }")]
    [TestCase("[EnforcePure] public void M(Box[] a, Box x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; }")]
    [TestCase("[EnforcePure] public void M(string[] a, string x) { Contract.Requires(a != null && a.Length > 0); a[0] ??= x; }")]
    [TestCase(
        "public bool M(string[] a, string x) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<bool>()); return (a[0] ??= x) == x; }"
    )]
    [TestCase("[DoesNotThrow] public void M(Box b, object x) { b.O ??= x; }")]
    [TestCase("[DoesNotThrow] public void M(Box b, object x) { b.F ??= x; }")]
    // The store does not go to the object the variable names after the right-hand side reassigned it.
    [TestCase(
        "public bool M(Box a, Box c, object x) { Contract.Requires(a != null && c != null && a != c && x != null && a.O == null && c.O == null); Contract.Ensures(Contract.Result<bool>()); var p = a; p.O ??= ((p = c) != null ? x : x); return c.O == x; }"
    )]
    public async Task ACoalescedStoreIsNotMoreThanItIs(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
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
