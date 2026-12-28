using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An extension method named through its class converts like any static method.
// A closed extension delegate binds its receiver as the first argument.
[TestFixture]
public sealed class ExtensionMethodGroupTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public static class Text { public static int Count; public static void Bump(this string s) { Count++; } }\n";

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Text.Count = 0; Action<string> a = Text.Bump; a(null); return Text.Count; }",
        "Unknown"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Action<string> a = Text.Bump; return 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static int M(string s) { Action a = s.Bump; return 1; }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string s) { return s.Bump; }", "Proven")]
    [TestCase("[DoesNotThrow] public static Action M(string s) { return new Action(s.Bump); }", "Proven")]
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
