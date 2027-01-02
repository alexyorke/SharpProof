using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CSharpConstructSoundnessTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public sealed class Box { public int Value; }\n"
        + "public struct Custom { public int N; public override string ToString() => N.ToString(); }\n"
        + "public abstract record Choice { public sealed record First(int Value) : Choice; public sealed record Second(string Value) : Choice; }\n"
        + "public static class Helper { public static void Sink(object[] items) { } }\n";

    [TestCase(
        "public static string M(object o) { Contract.Requires(o == null); Contract.Ensures(Contract.Result<string>() == null); return (string)o; }"
    )]
    [TestCase(
        "public static string M() { Contract.Ensures(Contract.Result<string>() == null); object o = new Box(); return o as string; }"
    )]
    [TestCase(
        "public static int M(object o) { Contract.Ensures(Contract.Result<int>() >= 0); var s = o as string; return s == null ? 0 : s.Length; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 7); object o = new Box(); return o switch { string s => s.Length, System.DateTime dt => dt.Year, var _ => 7 }; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is var v && v == null ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -100 && x < 100); Contract.Ensures(Contract.Result<int>() == x + 1); return x switch { var v => v + 1 }; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -100 && x < 100); Contract.Ensures(Contract.Result<int>() == x + 1); Helper.Sink(new object[] { new Box(), null }); return x + 1; }"
    )]
    [TestCase(
        "public static int M(string s, string a, string b, string c, bool f) { Contract.Requires(s != null && a != null && b != null && c != null && s.Length < 10 && a.Length < 10 && b.Length < 10 && c.Length < 10); Contract.Ensures(Contract.Result<int>() >= 0); s += $\"prefix {a} \" + $\"middle {b} {(f ? a : b)} end {c}\"; return s.Length; }"
    )]
    public async Task SoundClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static string M(object o) => (string)o;")]
    [TestCase("[DoesNotThrow] public static string M() { object o = new Box(); return (string)o; }")]
    [TestCase("public static string M(object o) { Contract.Ensures(Contract.Result<string>() != null); return o as string; }")]
    [TestCase("public static string M(object o) { Contract.Ensures(Contract.Result<string>() == null); return o as string; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(object[] a) { Contract.Requires(a != null); int n = 0; foreach (string s in a) { n++; } return n; }"
    )]
    [TestCase("[ZeroAllocations] public static void M(Box b) { Helper.Sink(new object[] { b }); }")]
    [TestCase("[ZeroAllocations] public static string M(string s) => $\"{s,5}\";")]
    [TestCase("[ZeroAllocations] public static string M(char c) => $\"{c,3}\";")]
    [TestCase("[ZeroAllocations] public static string M(bool b) => $\"{b:X}\";")]
    [TestCase("[ZeroAllocations] public static string M(System.ReadOnlySpan<char> s) => $\"a{s}\";")]
    [TestCase("[DoesNotThrow] public static string M(Custom? c) => $\"{c}\";")]
    [TestCase("[EnforcePure] public static string M(Custom? c) => $\"{c}\";")]
    [TestCase(
        "[EnforcePure] public static void M(System.Text.StringBuilder sb, int x) { Contract.Requires(sb != null); sb.Append($\"x={x}\"); }"
    )]
    [TestCase(
        "[EnforcePure] public static void M() { _ = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, 1, null); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M() { _ = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, 1, null); }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string a, string b, string c, bool f) { s += $\"prefix {a} \" + $\"middle {b} {(f ? a : b)} end {c}\"; return s; }"
    )]
    [TestCase("public static int M(object o) { Contract.Ensures(Contract.Result<int>() == 1); return o is System.DateTime ? 1 : 0; }")]
    [TestCase(
        "public static int M((bool, int) t) { Contract.Ensures(Contract.Result<int>() == 1); return t switch { (true, > 0) => 1, _ => 2 }; }"
    )]
    [TestCase(
        "public static int M(Choice c) { Contract.Ensures(Contract.Result<int>() == 1); return c switch { Choice.First(var v) => v, _ => 0 }; }"
    )]
    public async Task UnsoundClaimsAreNeverProven(string member)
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
