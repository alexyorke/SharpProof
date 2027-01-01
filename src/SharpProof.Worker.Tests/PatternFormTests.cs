using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PatternFormTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public class Block { public Block Parent; }
        public sealed class Paragraph : Block { }
        """;

    [TestCase("[EnforcePure] public static bool M<T>(T x) { return x is null; }")]
    [TestCase(
        "public static bool M(byte[] data) { Contract.Ensures(Contract.Result<bool>() == (data != null && data.Length >= 2 && data[0] == 0xCA && data[1] == 0xFE)); return data is [0xCA, 0xFE, ..]; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(long[] values) { return values is [> 0L, .., -1L]; }")]
    [TestCase(
        "public static bool M(ushort[] data) { Contract.Ensures(Contract.Result<bool>() == (data != null && data.Length >= 2 && data[0] != 0 && data[data.Length - 1] == 0)); return data is [var first, .., 0] && first != 0; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(int[] a) { return a is [1, .., 3]; }")]
    [TestCase("[DoesNotThrow] public static bool M(char[] a) { return a is ['a', .., 'z']; }")]
    [TestCase("[DoesNotThrow] public static bool M(bool[] a) { return a is [true, .., false]; }")]
    [TestCase(
        "public static bool M(bool[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length == 2 && a[0] && !a[1])); return a is [true, false]; }"
    )]
    [TestCase(
        "public static bool M(char[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 'a')); return a is ['a', ..]; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(int[] a) { return a is [1, ..] matched && matched.Length > 0; }")]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 1)); return a is [1, ..] matched && matched.Length > 0; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(char[] a) { return a is [var first, ..] && first == 'a'; }")]
    [TestCase(
        "public static bool M(char[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 'a')); return a is [var first, ..] && first == 'a'; }"
    )]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(!Contract.Result<bool>() || (a != null && a.Length >= 2)); return a is [1, .., 3]; }"
    )]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length == 2 && a[0] == 1 && a[1] == 3)); return a is [1, 3]; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(int[] a) { return a is [var first, ..] && first == 1; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a) { return a is [> 0 and var first, ..] ? 10 / first : 0; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a) { return a is [.., int last and not 0] ? 10 / last : 0; }")]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 1)); return a is [var first, ..] and [1, ..] && first == 1; }"
    )]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length >= 2 && a[0] == a[a.Length - 1])); return a is [var first, .., _] and [.., var last] && first == last; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is [> 'a' and var first, ..] && first == 'z'; }")]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 1)); return a is [var first, ..] && first == 1; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is ['{', .., '}']; }")]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is [var first, ..] && first == 'a'; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length >= 2)); return s is [var first, .., var last]; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is [>= '0' and <= '9', ..]; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>() || (s != null && s.Length >= 2)); return s is [> 'a', .., not 'z']; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is ['a', ..] matched && matched.Length > 0; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length > 0)); return s is [_, ..] matched && matched.Length > 0; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return s is ['a', .. var rest] && rest.Length > 0; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>() || s != null); return s is ['a', .. var rest] && rest.Length > 0; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null)); return s is [.. var rest] && rest != null; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length >= 2)); return s is [var first, .. var rest, var last] matched && matched == s && rest != null; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(string s) { return s is [.. var rest, 'z'] && rest.Length > 0; }"
    )]
    [TestCase("[EnforcePure] public static bool M(string s) { return s is ['a', _, ..]; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length == 0)); return s is []; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length >= 2)); return s is [_, .., _]; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>() || (s != null && s.Length == 2)); return s is ['a', 'b']; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>() || (s != null && s.Length >= 2)); return s is ['a', .., 'b']; }"
    )]
    [TestCase("public static bool M(string s) { Contract.Ensures(s != null || Contract.Result<bool>()); return s is not ['a', ..]; }")]
    [TestCase("[EnforcePure] public static bool M<T>(T x) where T : class { return x is not null; }")]
    [TestCase("[DoesNotThrow] public static T M<T>(T x) where T : class { if (x is null) { return null; } return x; }")]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s == \".\" || s == \",\")); return s is \".\" or \",\"; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == !(s == \".\" || s == \",\")); return s is not (\".\" or \",\"); }"
    )]
    [TestCase("[DoesNotThrow] public static int M(Block b) { if (b is not Paragraph p) { return 0; } return 1; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(Block b) { if (b == null || b.Parent is not { } parent) { return 0; } return parent.Parent == null ? 1 : 2; }"
    )]
    [TestCase(
        "public static int M(Block b) { Contract.Ensures(Contract.Result<int>() == (b == null ? 0 : 1)); return b is { } x ? 1 : 0; }"
    )]
    [TestCase(
        "private static bool IsNull<T>(T x) { return x is null; } public static bool M(int i) { Contract.Ensures(!Contract.Result<bool>()); return IsNull(i); }"
    )]
    public async Task PatternsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static bool M(byte[] data) { Contract.Ensures(Contract.Result<bool>() == (data != null && data.Length >= 2 && data[0] == 0xCA && data[1] == 0xFF)); return data is [0xCA, 0xFE, ..]; }"
    )]
    [TestCase("public static bool M<T>(T x) where T : class { Contract.Ensures(Contract.Result<bool>()); return x is null; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a) { return a is [>= 0 and var first, ..] ? 10 / first : 0; }")]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length > 0 && a[0] == 2)); return a is [var first, ..] and [1, ..] && first == 1; }"
    )]
    [TestCase(
        "public static bool M(int[] a) { Contract.Ensures(Contract.Result<bool>() == (a != null && a.Length >= 2)); return a is [var first, .., _] and [.., var last] && first == last; }"
    )]
    [TestCase("public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return s is \".\"; }")]
    [TestCase("[DoesNotThrow] public static int M(Block b) { if (b is not { } x) { return b.Parent == null ? 0 : 1; } return 2; }")]
    [TestCase("[DoesNotThrow] public static int M(Block b) { return b.Parent is not { } parent ? 0 : 1; }")]
    public async Task WrongPatternClaimsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>() || s != null); return s is \"\\uD800\"; }")]
    public async Task MalformedStringPatternsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null)); return s is [.. var rest, _] && rest != null; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length >= 2)); return s is [var first, .. var rest, 'z'] matched && matched == s && rest != null; }"
    )]
    [TestCase(
        "[ZeroAllocations] public static bool M(string s) { return s is [.. var rest, 'z'] && rest.Length > 0; }"
    )]
    public async Task StringSliceClaimsRespectTheShapeCharactersAndAllocation(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length == 1)); return s is ['a']; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length > 0)); return s is ['a', ..]; }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>() == (s != null && s.Length > 0)); return s is [> 'a', ..]; }"
    )]
    public async Task ALengthCheckAloneDoesNotProveTheCharacterMatch(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
