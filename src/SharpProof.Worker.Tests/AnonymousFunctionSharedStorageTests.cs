using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionSharedStorageTests
{
    [TestCase(
        "System.Action callback = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; x = 6; hook(callback); return x;"
    )]
    [TestCase(
        "System.Action callback = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; if (x == 5) { hook(callback); } return x;"
    )]
    [TestCase(
        "System.Action first = () => System.GC.KeepAlive(x); hook(first); System.Action second = () => { static void Local() { } Local(); }; return x;"
    )]
    [TestCase("System.Action first = () => x++; System.Action second = () => { static void Local() { } Local(); }; hook(first); return x;")]
    [TestCase(
        "System.Action callback = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; try { hook(callback); } catch (System.Exception) { return x; } return 5;"
    )]
    [TestCase(
        "System.Action callback = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; try { hook(callback); } catch (System.Exception) when (x == 5) { return x; } return x;"
    )]
    public async Task UnknownCallCanChangeCapturedStorage(string body)
    {
        var result = await ResultAsync(body, 5);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ExplicitWriteAfterTheUnknownCallRestoresTheValue()
    {
        const string body =
            "System.Action callback = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; hook(callback); x = 6; return x;";
        var result = await ResultAsync(body, 6);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedFilterFramesInvalidateCalleeCapturedStorage(bool nested)
    {
        var source =
            "using SharpProof.Attributes; public static class C { "
            + "public static int M(int n, System.Action<System.Action> hook) { Contract.Ensures(Contract.Result<int>() == 5); "
            + "try { return "
            + (nested ? "Middle(hook)" : "Helper(hook)")
            + "; } catch (System.Exception) when (n > 0) { return 5; } } "
            + (nested ? "static int Middle(System.Action<System.Action> hook) => Helper(hook); " : "")
            + "static int Helper(System.Action<System.Action> hook) { int x = 5; System.Action a = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; "
            + "if (x == 5) { hook(a); return x; } return 5; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedFilterFramesPreserveLaterOwnerWrites(bool nested)
    {
        var source =
            "using SharpProof.Attributes; public static class C { "
            + "public static int M(int n, System.Action<System.Action> hook) { Contract.Ensures(Contract.Result<int>() == 5); "
            + "try { return "
            + (nested ? "Middle(hook)" : "Helper(hook)")
            + "; } catch (System.Exception) when (n > 0) { return 5; } } "
            + (nested ? "static int Middle(System.Action<System.Action> hook) => Helper(hook); " : "")
            + "static int Helper(System.Action<System.Action> hook) { int x = 5; System.Action a = () => { static void Local() { } Local(); System.GC.KeepAlive(x); }; "
            + "hook(a); x = 5; return x; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string body, int expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var source =
            "using SharpProof.Attributes; public static class C { public static int M(System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<int>() == "
            + expected.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "); int x = 5; "
            + body
            + " } }";
        return await ResultForSourceAsync(source);
    }

    private static async Task<WorkerClaimResult> ResultForSourceAsync(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
