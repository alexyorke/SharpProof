using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ExtensionMethodGroupTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public static class Text { public static int Count; public static void Bump(this string s) { Count++; } }\n"
        + "public static class Notifications { public static void Notify<T>(this T item) where T : class { throw new InvalidOperationException(); } }\n"
        + "public interface IBox { int M(); }\n"
        + "public readonly struct RS10 : IBox { public readonly int X; public RS10(int x) { X = x; } public int M() => X; }\n";

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Text.Count = 0; Action<string> a = Text.Bump; a(null); return Text.Count; }",
        "Unknown"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Action<string> a = Text.Bump; return 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(string s) { Action a = s.Bump; return 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string s) { return s.Bump; }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string s) { return new Action(s.Bump); }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M<T>(T item) where T : class => item.Notify;", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(int[][] rows) => new Action(rows.Notify);", "Proven")]
    [TestCase(
        "[DoesNotThrow] public static Action M(int[][] rows) => Next(rows).Notify; "
            + "static int[][] Next(int[][] rows) => throw new InvalidOperationException();",
        "Refuted"
    )]
    [TestCase(
        "public static int M(int[][] rows) { Contract.Ensures(Contract.Result<int>() == 1); "
            + "int count = 0; Action unused = Next(rows, ++count).Notify; return count; } "
            + "static int[][] Next(int[][] rows, int index) => rows;",
        "Proven"
    )]
    [TestCase(
        "public static int M(int[][] rows) { Contract.Ensures(Contract.Result<int>() == 1); "
            + "int count = 0; Action unused = Next(rows, --count).Notify; return count; } "
            + "static int[][] Next(int[][] rows, int index) => rows;",
        "Refuted"
    )]
    [TestCase("[DoesNotThrow] public static Action M(object item) => (item as string).Bump;", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string value, string next) => new Action((value = next).Bump);", "Proven")]
    [TestCase(
        "[DoesNotThrow] public static Action M(string value) => (value = Next()).Bump; "
            + "static string Next() => throw new InvalidOperationException();",
        "Refuted"
    )]
    [TestCase(
        "public static int M(string value) { Contract.Ensures(Contract.Result<int>() == 1); "
            + "int count = 0; Action unused = (value = Next(++count)).Bump; return count; } static string Next(int n) => \"item\";",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public static Action M(bool choose, string a, string b) => (choose ? a : b).Bump;", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string s) => Next(s ?? string.Empty).Bump; static string Next(string s) => s;", "Proven")]
    [TestCase(
        "[DoesNotThrow] public static Action M(bool choose) { Contract.Requires(choose); return (choose ? \"ok\" : Next()).Bump; } "
            + "static string Next() => throw new InvalidOperationException();",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static Action M(bool choose) => (choose ? \"ok\" : Next()).Bump; "
            + "static string Next() => throw new InvalidOperationException();",
        "Refuted"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0); Text.Count = 0; Action a = s.Bump; a(); return Text.Count; }",
        "Unknown"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M() { Action a = Next().Bump; return 1; } static string Next() { throw new InvalidOperationException(); }",
        "Refuted"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M() { Action a = new Action(Next().Bump); return 1; } static string Next() { throw new InvalidOperationException(); }",
        "Refuted"
    )]
    [TestCase("[DoesNotThrow] public static int M(RS10 s) => ((IBox)s).M();", "Proven")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 7); var s = new RS10(7); return ((IBox)s).M(); }",
        "Proven"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 8); var s = new RS10(7); return ((IBox)s).M(); }",
        "Refuted"
    )]
    public async Task ClaimsOverAnExtensionMethodDelegate(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
