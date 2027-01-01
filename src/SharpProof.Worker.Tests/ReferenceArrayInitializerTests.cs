using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ReferenceArrayInitializerTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public sealed class Box { public int F; }\n"
        + "public static class Globals { public static int Count; public static object Counted() { Count++; return null; } "
        + "public static object Fails() { throw new System.InvalidOperationException(); } "
        + "public static void Poke(object[] a) { ((Box)a[0]).F = 2; } }\n";

    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var a = new object[] { x.ToString(), null }; return x + 1; }"
    )]
    [TestCase(
        "public static int M(string s, int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var a = new[] { s, \"b\" }; return x + 1; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 3); var a = new[] { s, \"b\", s }; return a.Length; }"
    )]
    [TestCase("public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); string[] a = [s, \"b\"]; return a.Length; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 2); var n = x; var cells = new int[1, 2][] { { new[] { n++ }, new[] { n++ } } }; return n; }"
    )]
    [TestCase(
        "public static int M(int[] first, int[] second) { Contract.Ensures(Contract.Result<int>() == 1); var cells = new int[2, 1][] { { first }, { second } }; return cells == null ? 0 : 1; }"
    )]
    [TestCase(
        "public static int M(Box o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<int>() == 2); var a = new object[] { o, new Box() }; return a.Length; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 2); var y = x; var a = new object[] { y++, y++ }; return y; }"
    )]
    [TestCase(
        "public static int M(Box o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<int>() == 1); o.F = 1; var a = new object[] { o }; return o.F; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var a = new decimal[] { 0.25m, 7m }; return a.Length; }"
    )]
    [TestCase(
        "public static int M(System.DateTime date) { Contract.Ensures(Contract.Result<int>() == 2); var a = new[] { date, date }; return a.Length; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var a = new double[] { 0.25d, 7d }; return a.Length; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int n) { double[] a = [1d, 2d]; return a.Length; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var a = new float[] { 0.25f, 7f }; return a.Length; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int n) { float[] a = [1f, 2f]; return a.Length; }")]
    [TestCase("public static int M<T>(T t) { Contract.Ensures(Contract.Result<int>() == 2); var a = new T[] { t, t }; return a.Length; }")]
    [TestCase(
        "public static int M(System.Guid g) { Contract.Ensures(Contract.Result<int>() == 1); var a = new[] { g }; return a.Length; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); var a = new (int, int)[] { (x, x) }; return a.Length; }"
    )]
    [TestCase(
        "public static int M(int? n) { Contract.Ensures(Contract.Result<int>() == 2); var a = new int?[] { n, null }; return a.Length; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Requires(n > -1000 && n < 1000); Contract.Ensures(Contract.Result<int>() == n + 2); var i = n; int?[] a = [i++, null, i++]; return i; }"
    )]
    [TestCase(
        "public static System.Collections.IEnumerable M(byte[] row) { Contract.Ensures(Contract.Result<System.Collections.IEnumerable>() != null); return new[] { row }; }"
    )]
    [TestCase(
        "public static System.Collections.IEnumerable M(byte[] row, System.Collections.IEnumerable prior) { Contract.Ensures(Contract.Result<System.Collections.IEnumerable>() != prior); return new[] { row }; }"
    )]
    [TestCase(
        "public static System.Collections.Generic.IEnumerable<int[][]> M(int[][] rows) { Contract.Ensures(Contract.Result<System.Collections.Generic.IEnumerable<int[][]>>() != null); return new[] { rows, rows }; }"
    )]
    [TestCase(
        "public static System.Collections.IEnumerable M(int[][] rows, System.Collections.IEnumerable prior) { Contract.Ensures(Contract.Result<System.Collections.IEnumerable>() != prior); return new[] { rows }; }"
    )]
    [TestCase("[EnforcePure] public static System.Collections.IEnumerable M(int[][] rows) => new[] { rows, rows };")]
    public async Task AClaimThatDoesNotDependOnTheElementsIsProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Cell[] cells = [copy, copy = second];", "~n", true)]
    [TestCase("var cells = new[] { copy, copy = second };", "~n", true)]
    [TestCase("Cell[] cells = [copy, copy = second];", "n", false)]
    [TestCase("var cells = new[] { copy, second }; cells[0] = second;", "n", true)]
    [TestCase("var cells = new[] { copy, second }; cells[0] = second;", "~n", false)]
    public async Task AStructInitializerCapturesValuesInOrder(string initializer, string expected, bool proven)
    {
        var source = "using SharpProof.Attributes; public struct Cell { public int N; } "
            + "public static class C { public static int M(int n) { Contract.Ensures(Contract.Result<int>() == " + expected + "); "
            + "Cell copy = default; copy.N = n; Cell second = default; second.N = ~n; "
            + initializer + " return copy.N; } }";
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var callable = project.Snapshot.Callables.Single();
        Assert.That(callable.Total?.IsBodyAbstraction, Is.False, $"{callable.FailureReason} {callable.Diagnostic?.Code}");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase(
        "public static int M(Box o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<int>() == 1); var a = new object[] { o }; return a[0] == o ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var o = new Box(); var a = new object[] { o }; o.F = 1; Globals.Poke(a); return o.F; }"
    )]
    [TestCase(
        "public static int M(Box o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<int>() == 1); var a = new object[] { o }; o.F = 1; Globals.Poke(a); return o.F; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; var a = new object[] { Globals.Counted() }; return Globals.Count - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { var a = new object[] { Globals.Fails() }; return x; }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { var cells = new int[1, 2][] { { new[] { x++ }, new[] { 1 / x } } }; return x; }")]
    [TestCase("[ZeroAllocations] public static int M(int[] row) { var cells = new int[2, 1][] { { row }, { row } }; return 0; }")]
    [TestCase("[EnforcePure] public static int M(int x) { var a = new object[] { Globals.Counted() }; return x; }")]
    [TestCase("[ZeroAllocations] public static int M(int x) { var a = new object[] { null }; return x; }")]
    [TestCase("[ZeroAllocations] public static int M(string s) { string[] a = [s]; return 1; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var a = new decimal[] { 0.25m }; return a[0] == 7m ? 1 : 0; }"
    )]
    [TestCase("[ZeroAllocations] public static int M() { var a = new decimal[] { 0.25m }; return a.Length; }")]
    [TestCase("[ZeroAllocations] public static int M(System.DateTime date) { var a = new[] { date }; return a.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(System.DateTime date) { var a = new[] { date.AddMinutes(1) }; return a.Length; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var a = new double[] { 0.25d }; return a[0] == 7d ? 1 : 0; }"
    )]
    [TestCase("[ZeroAllocations] public static int M() { var a = new double[] { 0.25d }; return a.Length; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var a = new float[] { 0.25f }; return a[0] == 7f ? 1 : 0; }"
    )]
    [TestCase("[ZeroAllocations] public static int M() { var a = new float[] { 0.25f }; return a.Length; }")]
    [TestCase(
        "public static int M(System.Guid g) { Contract.Ensures(Contract.Result<int>() == 1); var a = new[] { g }; return a[0] == g ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; var a = new[] { Globals.Counted() == null ? default(System.Guid) : default }; return Globals.Count - before; }"
    )]
    [TestCase(
        "public static int M(Box o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<int>() == 1); var a = new[] { (o, 1) }; o.F = 1; Globals.Poke(new object[] { a[0].Item1 }); return o.F; }"
    )]
    [TestCase("[EnforcePure] public static int M<T>(T t) { var a = new T[] { t }; return 1; }")]
    [TestCase("[ZeroAllocations] public static int M<T>(T t) { var a = new T[] { t }; return 1; }")]
    [TestCase("[ZeroAllocations] public static int M(int? n) { var a = new int?[] { n, null }; return a.Length; }")]
    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>()); var a = new int?[] { n, null }; return a[0] == n; }"
    )]
    [TestCase("[ZeroAllocations] public static System.Collections.IEnumerable M(byte[] row) => new[] { row };")]
    [TestCase("[DoesNotThrow] public static System.Collections.IEnumerable M(int i) => new[] { new byte[1 / i] };")]
    [TestCase("[EnforcePure] public static System.Collections.IEnumerable M(int[][] rows, int[][][] storage) => new[] { rows, storage[0] = rows };")]
    [TestCase("[ZeroAllocations] public static System.Collections.IEnumerable M(int[][] rows) => new[] { rows };")]
    public async Task TheStoresProveNothingAboutWhatTheyReadWriteOrRun(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("string", 2, "Proven")]
    [TestCase("string", 1, "Refuted")]
    [TestCase("Box", 2, "Proven")]
    [TestCase("Box", 1, "Refuted")]
    public async Task ExpandedReferenceArgumentsReachTheSourceBody(string type, int expected, string outcome)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(outcome);
        var result = await ResultAsync($$"""
            static int Count(params {{type}}[] values) => values.Length;
            public static int M({{type}} value)
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                return Count(value, value);
            }
            """);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [Test]
    public async Task ASourceCallCannotHideAWriteThroughItsExpandedArray()
    {
        var result = await ResultAsync("""
            static void Update(params Box[] values) { values[0].F = 5; }
            public static int M()
            {
                Contract.Ensures(Contract.Result<int>() == 0);
                var item = new Box();
                Update(item);
                return item.F;
            }
            """);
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
