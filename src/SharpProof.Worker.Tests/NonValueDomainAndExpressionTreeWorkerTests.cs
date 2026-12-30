using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NonValueDomainAndExpressionTreeWorkerTests
{
    [TestCase(
        "static int Read(dynamic value, int n) => (object)value == null ? 0 : n + 1; " +
        "public static int M(string text, int n) { Contract.Requires(text != null && n >= 0 && n < 100); Contract.Ensures(Contract.Result<int>() == n + 1); return Read(text, n); }",
        "Proven"
    )]
    [TestCase(
        "static int Read(dynamic value, int n) => (object)value == null ? 0 : n + 1; " +
        "public static int M(string text, int n) { Contract.Requires(text != null && n >= 0 && n < 100); Contract.Ensures(Contract.Result<int>() == 0); return Read(text, n); }",
        "Refuted"
    )]
    [TestCase(
        "static dynamic Forward(dynamic value) => value; " +
        "public static bool M(object input) { Contract.Requires(input != null); Contract.Ensures(Contract.Result<bool>()); return (object)Forward(input) != null; }",
        "Proven"
    )]
    [TestCase(
        "static dynamic Forward(dynamic value) => value; " +
        "public static bool M(object input) { Contract.Requires(input != null); Contract.Ensures(!Contract.Result<bool>()); return (object)Forward(input) != null; }",
        "Refuted"
    )]
    [TestCase(
        "static int Read(dynamic value) => value is string s ? s.Length : -1; " +
        "[DoesNotThrow] public static int M(object value) => Read(value);",
        "Proven"
    )]
    [TestCase(
        "static T[][] Copy<T>(T[][] rows) => new T[][] { rows[0] }; " +
        "[DoesNotThrow] public static int M() => Copy(new int[0][]).Length;",
        "Refuted"
    )]
    [TestCase(
        "static T[][] Copy<T>(T[][] rows) => new T[][] { rows[0] }; " +
        "[DoesNotThrow] public static int M(int[][] rows) { Contract.Requires(rows != null && rows.Length > 0); return Copy(rows).Length; }",
        "Proven"
    )]
    [TestCase(
        "static int Count(int[][] rows = null) => rows == null ? 0 : rows.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Count(); }",
        "Proven"
    )]
    [TestCase(
        "static int Count(int[][] rows = null) => rows.Length; " +
        "[DoesNotThrow] public static int M() => Count();",
        "Refuted"
    )]
    [TestCase(
        "static int Count(params int[][] rows) => rows.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Count(); }",
        "Proven"
    )]
    [TestCase(
        "static int[][] MakeRows => new int[2][]; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); return MakeRows.Length; }",
        "Proven"
    )]
    [TestCase(
        "static int[][] MakeRows => new int[2][]; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); return MakeRows.Length; }",
        "Refuted"
    )]
    [TestCase(
        "static int Count(int[][] rows) => rows.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); return Count(new int[3][]); }",
        "Proven"
    )]
    [TestCase(
        "static int Count(in int[][] rows) => rows.Length; " +
        "public static int M(int[][] rows) { Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() == rows.Length); return Count(in rows); }",
        "Proven"
    )]
    [TestCase(
        "static int Count(in int[][] rows) => rows.Length; " +
        "[DoesNotThrow] public static int M() => Count(null);",
        "Refuted"
    )]
    [TestCase(
        "static void Reset(ref int[][] rows) => rows = new int[2][]; " +
        "public static int M(int[][] rows) { Contract.Ensures(Contract.Result<int>() == 2); Reset(ref rows); return rows.Length; }",
        "Proven"
    )]
    [TestCase(
        "static void Reset(ref int[][] rows) => rows = null; " +
        "[DoesNotThrow] public static int M(int[][] rows) { Contract.Requires(rows != null); Reset(ref rows); return rows.Length; }",
        "Refuted"
    )]
    [TestCase(
        "static void Copy(int[][] source, out int[][] rows) => rows = source; " +
        "public static bool M(int[][] source) { Contract.Ensures(Contract.Result<bool>()); Copy(source, out var rows); return rows == source; }",
        "Proven"
    )]
    [TestCase(
        "static int Count(in int[][] rows = null) => rows == null ? 0 : rows.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Count(); }",
        "Proven"
    )]
    [TestCase(
        "static int Count(in int[][] rows, int[][] next) => rows.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var rows = new int[1][]; return Count(in rows, rows = new int[3][]); }",
        "Proven"
    )]
    [TestCase(
        "static int Count(int[][] original, ref int[][] rows, int[][] next) => original.Length; " +
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var rows = new int[1][]; return Count(rows, ref rows, rows = new int[3][]); }",
        "Proven"
    )]
    public async Task NonValueDomainStaticCallsVerifySoundly(string members, string outcome)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var source = "using SharpProof.Attributes;\npublic static class C {\n" + members + "\n}\n";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
