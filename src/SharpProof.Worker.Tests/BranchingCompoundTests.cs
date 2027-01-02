using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class BranchingCompoundTests
{
    private const string Types = "using SharpProof.Attributes;\n";

    [TestCase(
        "public bool M(System.Action first) { Contract.Ensures(Contract.Result<bool>()); var local = first; return object.ReferenceEquals(local += (local = null), first); }"
    )]
    [TestCase(
        "public bool M(System.Action first) { Contract.Ensures(Contract.Result<bool>()); var local = first; return object.ReferenceEquals(local -= (local = null), first); }"
    )]
    [TestCase(
        "public bool M(System.Action first, bool h) { Contract.Ensures(Contract.Result<bool>()); var local = first; local += h ? (local = null) : null; return object.ReferenceEquals(local, first); }"
    )]
    [TestCase(
        "public bool M(System.Action right) { Contract.Ensures(Contract.Result<bool>()); System.Action local = null; return object.ReferenceEquals(local += right, right); }"
    )]
    [TestCase(
        "public bool M(System.Action right) { Contract.Ensures(Contract.Result<bool>()); System.Action local = null; return (local -= right) == null; }"
    )]
    [TestCase(
        "public bool M(System.Action first, System.Action right) { Contract.Requires(first != null); Contract.Ensures(Contract.Result<bool>()); var local = first; return (local += right) != null; }"
    )]
    public async Task LocalDelegateUpdatesPreserveAliasAndEvaluationOrder(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "[DoesNotThrow] public System.Action<string> M(System.Action<string> left, System.Action<string> right) { var local = left; return local += right; }"
    )]
    [TestCase(
        "[DoesNotThrow] public System.Action<string> M(System.Action<string> left, System.Action<string> right) { var local = left; return local -= right; }"
    )]
    [TestCase(
        "[DoesNotThrow] public System.Action M(System.Action left) { var local = left; return local += Fail(); } static System.Action Fail() { throw new System.InvalidOperationException(); }"
    )]
    public async Task LocalDelegateUpdatesDoNotHideExceptions(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "System.Action h; public bool M(System.Action first) { Contract.Ensures(Contract.Result<bool>()); h = first; return object.ReferenceEquals(h += (h = null), first); }"
    )]
    [TestCase(
        "System.Action h; public bool M(System.Action first) { Contract.Ensures(Contract.Result<bool>()); h = first; h -= (h = null); return object.ReferenceEquals(h, first); }"
    )]
    [TestCase(
        "System.Action h; public bool M(System.Action right) { Contract.Ensures(Contract.Result<bool>()); h = null; return object.ReferenceEquals(h += right, right); }"
    )]
    [TestCase(
        "System.Action h; public bool M(C other, System.Action first) { Contract.Requires(other != null && other != this); Contract.Ensures(Contract.Result<bool>()); C target = this; h = first; target.h += (target = other).h = null; return object.ReferenceEquals(h, first); }"
    )]
    [TestCase(
        "static System.Action h; public static bool M(System.Action right) { Contract.Requires(right != null); "
            + "Contract.Ensures(Contract.Result<bool>()); return (h += right) != null; }"
    )]
    public async Task DelegateFieldUpdatesRetainTheOriginalReceiverAndValue(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("System.Action h; [EnforcePure] public void M(System.Action right) { h += right; }")]
    [TestCase("System.Action h; [DoesNotThrow] public void M(C other) { other.h -= null; }")]
    [TestCase("static System.Action h; [EnforcePure] public static void M(System.Action right) { h += right; }")]
    [TestCase("static System.Action h; [DoesNotThrow] public static void M(System.Action right) { h -= right; }")]
    public async Task DelegateFieldUpdatesExposeWritesAndFaults(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s - 1 : s)); t -= h ? 1 : 0; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s + 4 : s + 9)); t += h ? 4 : 9; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s * 3 : s * 4)); t *= h ? 3 : 4; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s + 4 : s + 9)); return t += h ? 4 : 9; }"
    )]
    [TestCase(
        "public int M(int s, bool h) { Contract.Requires(s > -1000 && s < 1000); Contract.Ensures(Contract.Result<int>() == (h ? s : s + 1)); int u = s; u += h ? 0 : 1; return u; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? 5 : 0)); t += h ? (t = 5) : 0; return t - s; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s + s : s + 1)); t += h ? t : 1; return t; }"
    )]
    [TestCase(
        "public int M(int t, bool h) { Contract.Requires(t > -1000 && t < 1000); Contract.Ensures(Contract.Result<int>() == (h ? 1 : 10)); int n = 0; t += h ? (n += 1) : (n += 10); return n; }"
    )]
    [TestCase(
        "[DoesNotThrow] public int M(int t, bool h) { Contract.Requires(t > -1000 && t < 1000); checked { t += h ? 1 : 2; } return t; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(byte[] data, bool h) { Contract.Requires(data != null && data.Length > 0); data[0] |= h ? (byte)4 : (byte)8; }"
    )]
    [TestCase(
        "public int M(byte[] data, bool h) { Contract.Requires(data != null && data.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); int i = 0; data[i++] |= h ? (byte)4 : (byte)8; return i; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 8 : 4)); var a = new int[1]; a[0] = 3; a[0] += h ? (a[0] = 5) : 1; return a[0]; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 9 : 5)); int? n = 4; n += h ? (n = 5) : 1; return n ?? -1; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 9 : 5)); int? n = 4; ref int? r = ref n; r += h ? (n = 5) : 1; return n ?? -1; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == -1); int? n = null; n += h ? (n = 5) : 1; return n ?? -1; }"
    )]
    [TestCase("[DoesNotThrow] public void M(bool h) { int? n = null; checked { n += h ? int.MaxValue : 1; } }")]
    [TestCase("[DoesNotThrow] public int M(bool h, ref int? n) { n = 4; n += h ? 1 : 2; return 1 / (n.HasValue ? 1 : 0); }")]
    public async Task ABranchingCompoundAssignmentStoresWhatTheOperatorComputed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 8 : 4)); var a = new[] { 3 }; a[0] += flag ? (a[0] = 5) : 1; return a[0]; }",
        true
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 10 : 4)); var a = new[] { 3 }; a[0] += flag ? (a[0] = 5) : 1; return a[0]; }",
        false
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == 0); var a = new[] { 12 }; int n = 0; try { a[1] /= flag ? (n = 2) : 1; } catch (System.IndexOutOfRangeException) { return n; } return -1; }",
        true
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == 0); var a = new[] { 12 }; int n = 0; try { a[1] = flag ? (n = 2) : 1; } catch (System.IndexOutOfRangeException) { return n; } return -1; }",
        false
    )]
    [TestCase(
        "[EnforcePure] public void M(int[] values, bool flag) { Contract.Requires(values != null && values.Length > 0); values[0] += flag ? 2 : 3; }",
        false
    )]
    public async Task CapturedLocationAndOldValuePrecedeOnlyTheRequiredOperandEffects(string member, bool proven)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("/=", "Contract.Result<int>() == -1 || Contract.Result<int>() == 0", true)]
    [TestCase("/=", "Contract.Result<int>() == -1 || Contract.Result<int>() == (flag ? 2 : 0)", false)]
    [TestCase("=", "Contract.Result<int>() == -1 || Contract.Result<int>() == (flag ? 2 : 0)", true)]
    [TestCase("=", "Contract.Result<int>() == -1 || Contract.Result<int>() == 0", false)]
    public async Task CaughtCallerArrayFaultsKeepTheRightOperandEffects(string assignment, string postcondition, bool proven)
    {
        var result = await ResultAsync(
            "public static int M(int[] a, int i, bool flag) { Contract.Ensures(" + postcondition + "); int n = 0; " +
            "try { a[i] " + assignment + " flag ? (n = 2) : 1; } catch (System.NullReferenceException) { return n; } " +
            "catch (System.IndexOutOfRangeException) { return n; } return -1; }");
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("5", "4", true)]
    [TestCase("2", "1", false)]
    public async Task NestedContractConditionKeepsTheFinallyWrite(string whenTrue, string whenFalse, bool proven)
    {
        var result = await ResultAsync(
            "public static int M(bool flag) { Contract.Ensures(Contract.Result<int>() == -1 || Contract.Result<int>() == " +
            "(flag ? " + whenTrue + " : " + whenFalse + ")); int n = 0; try { n = flag ? 2 : 1; } finally { n += 3; } return n; }");
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 8 : 4)); var a = new[] { 3 }; ref int slot = ref a[0]; slot += flag ? (a[0] = 5) : 1; return slot; }",
        true
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 10 : 4)); var a = new[] { 3 }; ref int slot = ref a[0]; slot += flag ? (a[0] = 5) : 1; return slot; }",
        false
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 8 : 4)); int n = 3; ref int slot = ref n; slot += flag ? (n = 5) : 1; return n; }",
        true
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 10 : 4)); int n = 3; ref int slot = ref n; slot += flag ? (n = 5) : 1; return n; }",
        false
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 61 : 21)); var a = new[] { 3, 5 }; int i = 0; ref int slot = ref a[i++]; slot ^= flag ? (a[0] = 5) : 1; return a[0] * 10 + i; }",
        true
    )]
    [TestCase(
        "public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 1 : 21)); var a = new[] { 3, 5 }; int i = 0; ref int slot = ref a[i++]; slot ^= flag ? (a[0] = 5) : 1; return a[0] * 10 + i; }",
        false
    )]
    public async Task CapturedReferenceUsesTheValueBeforeAnAliasedWrite(string member, bool proven)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(
        "public int Value; public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 8 : 4)); Value = 3; Value += flag ? (Value = 5) : 1; return Value; }",
        true
    )]
    [TestCase(
        "public int Value; public int M(bool flag) { Contract.Ensures(Contract.Result<int>() == (flag ? 10 : 4)); Value = 3; Value += flag ? (Value = 5) : 1; return Value; }",
        false
    )]
    [TestCase("static int Count; [DoesNotThrow] public static int M(bool flag) { Count += flag ? (Count = 5) : 1; return Count; }", true)]
    [TestCase("static int Count; [EnforcePure] public static int M(bool flag) { Count += flag ? (Count = 5) : 1; return Count; }", false)]
    public async Task CompoundMembersUseTheOriginalSlotAndKeepTheWriteEffect(string member, bool proven)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == s); t -= h ? 1 : 0; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? s : s - 1)); t -= h ? 1 : 0; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == s + 4); t += h ? 4 : 9; return t; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == (h ? 10 : 0)); t += h ? (t = 5) : 0; return t - s; }"
    )]
    [TestCase(
        "public int M(int t, int s, bool h) { Contract.Requires(s > -1000 && s < 1000 && t == s); Contract.Ensures(Contract.Result<int>() == s); return t += h ? 4 : 9; }"
    )]
    [TestCase("[DoesNotThrow] public int M(int t, bool h) { checked { t += h ? 1 : 2; } return t; }")]
    [TestCase("[DoesNotThrow] public int M(int t, bool h) { t /= h ? 0 : 1; return t; }")]
    [TestCase(
        "[EnforcePure] public void M(byte[] data, bool h) { Contract.Requires(data != null && data.Length > 0); data[0] |= h ? (byte)4 : (byte)8; }"
    )]
    [TestCase("[DoesNotThrow] public void M(byte[] data, bool h) { data[0] |= h ? (byte)4 : (byte)8; }")]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 10 : 4)); var a = new int[1]; a[0] = 3; a[0] += h ? (a[0] = 5) : 1; return a[0]; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 10 : 5)); int? n = 4; n += h ? (n = 5) : 1; return n ?? -1; }"
    )]
    [TestCase(
        "public int M(bool h) { Contract.Ensures(Contract.Result<int>() == (h ? 10 : 5)); int? n = 4; ref int? r = ref n; r += h ? (n = 5) : 1; return n ?? -1; }"
    )]
    [TestCase("[DoesNotThrow] public void M(bool h) { int? n = int.MaxValue; checked { n += h ? 1 : 0; } }")]
    [TestCase("[DoesNotThrow] public void M(bool h, int divisor) { int? n = null; n += h ? 1 / divisor : 0; }")]
    [TestCase("[DoesNotThrow] public int M(bool h, ref int? n) { n = 4; n += h ? (int?)null : 2; return 1 / (n.HasValue ? 1 : 0); }")]
    [TestCase("[EnforcePure] public void M(bool h, ref int? n) { n += h ? 1 : 2; }")]
    public async Task ABranchingCompoundAssignmentIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ARefWriteCanLeaveTheNullablePayloadUnknown()
    {
        var result = await ResultAsync("[DoesNotThrow] public int M(bool h, ref int? n) { n = 4; n += h ? 1 : 2; return 1 / (n ?? 0); }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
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
