using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringSliceTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null && s.Length > 9); Contract.Ensures(Contract.Result<int>() == 4); var i = 2; var r = s[i++..i++]; return i; }"
    )]
    [TestCase(
        "public static int M(string s, bool first) { Contract.Requires(s != null && s.Length > 9); Contract.Ensures(Contract.Result<int>() == 4); var i = 2; var r = s[i++..(first ? i++ : i++ + 1)]; return i; }"
    )]
    [TestCase(
        "public static int M(string s, bool first) { Contract.Requires(s != null && s.Length > 2); Contract.Ensures(Contract.Result<int>() == 0); try { var r = s[^1..(first ? 0 : 1)]; return 1; } catch (ArgumentOutOfRangeException) { return 0; } }"
    )]
    [TestCase(
        "public static int M(bool first) { Contract.Ensures(Contract.Result<int>() == 0); string s = null; int a = -1; try { var r = s[a..(first ? 0 : 1)]; return 1; } catch (NullReferenceException) { return 0; } }"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<bool>()); return s[..] != null; }"
    )]
    [TestCase(
        "public static bool M(string s, Range r) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<bool>()); return s[r] != null; }"
    )]
    [TestCase(
        "public static bool M(string s, Index i) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<bool>()); return s[i..] != null; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); string s = null; Range r = 0..1; try { var x = s[r]; return 1; } catch (NullReferenceException) { return 0; } }"
    )]
    [TestCase(
        "public static int M(string s, Index i) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == 1); var k = 0; var x = s[i..(k++ + 1)]; return k; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == 0); try { var r = s[(s.Length + 1)..]; return 1; } catch (ArgumentOutOfRangeException) { return 0; } }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == 0); try { var r = s[^0]; return 1; } catch (IndexOutOfRangeException) { return 0; } }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); string s = null; try { var r = s[1..]; return 1; } catch (NullReferenceException) { return 0; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(string s) { Contract.Requires(s != null && s.Length > 2); var c = s[^1]; return s[1..^1].Length; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(string s, int a) { Contract.Requires(s != null && a >= 0 && a < s.Length); _ = s[(Index)a]; return 1; }"
    )]
    [TestCase(
        "public static int M(string s, int a) { Contract.Requires(s != null && a < 0); Contract.Ensures(Contract.Result<int>() == 0); try { _ = s[(Index)a]; return 1; } catch (IndexOutOfRangeException) { return 0; } }"
    )]
    public async Task TheOrderAndTheFaultsAreProven(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("var i = 1; _ = data[i++..(first ? i++ : i++ + 1)]; return i;", true)]
    [TestCase("_ = data[^2..(first ? data.Length : data.Length - 1)]; return 1;", true)]
    [TestCase("var i = 3; _ = data[i++..(first ? 1 : 2)]; return i;", false)]
    [TestCase("_ = data[^1..(first ? 0 : 1)]; return 1;", false)]
    public async Task CapturedArrayBoundsDetermineSliceFaults(string body, bool proven)
    {
        var result = await ResultAsync(
            "[DoesNotThrow] public static int M(int[] data, bool first) { "
            + "Contract.Requires(data != null && data.Length >= 4); " + body + " }"
        );
        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(string s) { return s[..].Length; }")]
    [TestCase("[DoesNotThrow] public static int M(string s, int a) { Contract.Requires(s != null); return s[a..].Length; }")]
    [TestCase("[DoesNotThrow] public static int M(string s, int a) { Contract.Requires(s != null); return s[..a].Length; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(string s, int a, int b) { Contract.Requires(s != null && a >= 0 && b >= 0 && a <= s.Length && b <= s.Length); return s[a..b].Length; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(string s, int a) { Contract.Requires(s != null); return s[^a]; }")]
    [TestCase(
        "public static int M(string s, bool probe) { Contract.Requires(s != null && s.Length > 1); Contract.Ensures(Contract.Result<int>() == 1); if (probe) { return 0; } var r = s[1..]; var c = s[^1]; return 1; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == 0); try { var r = s[1..]; return 0; } catch (ArgumentOutOfRangeException) { return 1; } }"
    )]
    [TestCase("[DoesNotThrow] public static int M(string s, int a) { Contract.Requires(s != null); _ = s[(Index)a]; return 1; }")]
    public async Task AFaultOrAnEarlyReturnIsRefuted(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "[ZeroAllocations] public static int M(string s) { Contract.Requires(s != null && s.Length > 1); var r = s[1..]; return 1; }"
    )]
    [TestCase(
        "[ZeroAllocations] public static int M(string s, Range r) { Contract.Requires(s != null); var x = s[r]; return 1; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(string s, Range r) { Contract.Requires(s != null); return s[r].Length; }")]
    [TestCase("[DoesNotThrow] public static int M(string s, Range r) { return s[r].Length; }")]
    [TestCase("[DoesNotThrow] public static int M(string s, Index i) { Contract.Requires(s != null); return s[i..].Length; }")]
    [TestCase(
        "public static int M(string s, Range r) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() == 0); try { var x = s[r]; return 0; } catch (ArgumentOutOfRangeException) { return 1; } }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null && s.Length == 9); Contract.Ensures(Contract.Result<int>() == 5); return s[..5].Length; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Requires(s != null && s.Length == 9); Contract.Ensures(Contract.Result<int>() != 5); return s[..5].Length; }"
    )]
    public async Task TheLengthAndTheAllocationStayUnknown(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("object a = s[0..]; return a == (object)s;")]
    [TestCase("return object.ReferenceEquals(s[1..], s[1..]);")]
    [TestCase("object a = s[1..]; object b = s[1..]; return a == b;")]
    [TestCase("object a = s[1..]; object b = a; for (var i = 0; i < 2; i++) { b = s[1..]; } return a == b;")]
    [TestCase("return s[1..] == s;")]
    [TestCase("return s[^1] == 'a';")]
    [TestCase("Range r = 0..1; return s[r].Length == s.Length;")]
    [TestCase("Range r = 0..1; return object.ReferenceEquals(s[r], s[r]);")]
    [TestCase("Range r = 0..1; return s[r] == s;")]
    [TestCase("Index i = 0; return s[i..].Length == s.Length;")]
    public async Task NothingIsProvenAboutIdentityOrText(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        foreach (var claim in new[] { "Contract.Result<bool>()", "!Contract.Result<bool>()" })
        {
            var result = await ResultAsync(
                "public static bool M(string s) { Contract.Requires(s != null && s.Length > 1); Contract.Ensures("
                    + claim
                    + "); "
                    + body
                    + " }"
            );
            Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim + " " + result.Reason);
        }
    }

    [TestCase("return Rest(s) != null; } static string Rest(string value) { if (value.Length > 1) { return value[1..]; } return null;")]
    [TestCase(
        "return Pass(s[1..], s) != null; } static string Pass(string value, string s) { if (s.Length > 2) { return value; } return null;"
    )]
    public async Task ACalleeUnderABranchLeavesTheRunComplete(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(
            "public static bool M(string s) { Contract.Requires(s != null && s.Length > 1); Contract.Ensures(!Contract.Result<bool>()); "
                + body
                + " }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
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
