using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringSpanTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public class Sink { public virtual void Send(ReadOnlySpan<char> t) { } public void Read(in ReadOnlySpan<char> t) { } }\n";

    private const string Helpers =
        " static void Take(ReadOnlySpan<char> t) { } static int Length(ReadOnlySpan<char> t) { return t.Length; }"
        + " public static void Gate(int x, ReadOnlySpan<char> t) { Contract.Requires(x > 1); }"
        + " static void Set(ref int x, ReadOnlySpan<char> t) { x = 2; }";

    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; _ = s.Split((char)i++, (char)i++); return i; }"
    )]
    [TestCase(
        "public static bool M(string s, char a) { Contract.Ensures(Contract.Result<bool>()); _ = s.Split(a, a = ':'); return a == ':'; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(DivideByZeroException))] public static string[] M(string s, int x) { Contract.Requires(s == null && x == 0); return s.Split(',', (char)(1 / x)); }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; _ = s.Split(separator: [(char)i++, (char)i++]); return i; }"
    )]
    [TestCase(
        "public static bool M(string s, char a) { Contract.Ensures(Contract.Result<bool>()); _ = s.Split([a, a = ':']); return a == ':'; }"
    )]
    [TestCase(
        "[AllowedExceptions(typeof(DivideByZeroException))] public static string[] M(string s, int x) { Contract.Requires(s == null && x == 0); return s.Split([',', (char)(1 / x)]); }"
    )]
    public async Task SplitEvaluatesSeparatorsBeforeTheReceiverCheck(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static string[] M(string s) { Contract.Requires(s == null); return s.Split('/', '\\\\'); }")]
    [TestCase("[DoesNotThrow] public static string[] M(string s) { Contract.Requires(s == null); return s.Split(['/', '\\\\']); }")]
    [TestCase("[DoesNotThrow] public static string[] M(string s) { Contract.Requires(s == null); return s.Split([]); }")]
    [TestCase(
        "[DoesNotThrow] public static string[] M(string s) { return s.Split(':', Fail()); } static char Fail() { throw new InvalidOperationException(); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string[] M(string s) { return s.Split([':', Fail()]); } static char Fail() { throw new InvalidOperationException(); }"
    )]
    public async Task SplitRetainsReceiverAndSeparatorFaults(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static string[] M(string s, char a, char b) { Contract.Requires(s != null); return s.Split([a, b]); }")]
    [TestCase("[DoesNotThrow] public static string[] M(string s, char a, char b) { Contract.Requires(s != null); return s.Split((ReadOnlySpan<char>)[a, b]); }")]
    public async Task SplitCollectionExpressionsRetainOpaqueCallEffects(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M(string s) { Take(s); }")]
    [TestCase("[ZeroAllocations] public static void M(string s) { Take(s); }")]
    [TestCase("[DoesNotThrow] public static void M(Sink k, string s) { Contract.Requires(k != null && s == null); k.Read(s); }")]
    [TestCase("[ZeroAllocations] public static void M(Sink k, string s) { Contract.Requires(k != null); k.Read(s); }")]
    [TestCase("[DoesNotThrow] public static ReadOnlySpan<char> M(string text) => text;")]
    [TestCase("[ZeroAllocations] public static ReadOnlySpan<char> M(string text) => text;")]
    [TestCase(
        "[DoesNotThrow] public static ReadOnlySpan<char> M(string[] lines) { Contract.Requires(lines != null && lines.Length > 0); return lines[0]; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); var i = 0; Take(i++ == 0 ? s : null); return i; }"
    )]
    public async Task TheConversionNeitherThrowsNorAllocates(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return Length(\"a\"); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() != 1); return Length(\"a\"); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return Length((string)null); }")]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == s.Length); return Length(s); }"
    )]
    [TestCase(
        "public static int M(Sink k) { Contract.Requires(k != null); Contract.Ensures(Contract.Result<int>() == 0); try { k.Send(\"a\"); return 0; } catch (Exception) { return 1; } }"
    )]
    [TestCase("[DoesNotThrow] public static void M(string s) { Sink k = null; k.Send(s); }")]
    [TestCase("[DoesNotThrow] public static void M(Sink k) { Contract.Requires(k != null); k.Send(\"a\"); }")]
    [TestCase(
        "public static int M(Sink k, int[] a) { Contract.Requires(k != null && a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; k.Send(\"a\"); return a[0]; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var x = 1; Set(ref x, \"a\"); return x; }")]
    [TestCase(
        "[DoesNotThrow] public static ReadOnlySpan<char> M(string[] lines) { Contract.Requires(lines != null && lines.Length == 0); return lines[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(Sink k, string s) { Contract.Requires(k == null); k.Read(s); }")]
    public async Task NothingIsProvenAboutTheSpanOrTheCall(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(string s, bool probe) { Contract.Ensures(Contract.Result<int>() == 1); if (probe) { return 0; } Take(s); return 1; }"
    )]
    public async Task AFaultOrAnEarlyReturnIsRefuted(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task ACalleesBrokenPreconditionIsNotProven()
    {
        var result = await ResultAsync("public static void M(string s) { Gate(1, s); }", WorkerClaimKind.CallPrecondition);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, WorkerClaimKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + Helpers + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && (kind == null ? claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect : claim.Kind == kind)
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
