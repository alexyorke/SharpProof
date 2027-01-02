using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PropertyMutationTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public class Meter {\n"
        + "  int v; int ups; double d; decimal dec; nint ni;\n"
        + "  public int Level { get { return v; } set { v = value; ups++; } }\n"
        + "  public double DoubleLevel { get { return d; } set { d = value; ups++; } }\n"
        + "  public decimal DecimalLevel { get { return dec; } set { dec = value; ups++; } }\n"
        + "  public nint NativeLevel { get { return ni; } set { ni = value; ups++; } }\n"
        + "  System.Action?[] handlers = new System.Action?[2];\n"
        + "  public System.Action? this[int i] { get { return handlers[i]; } set { handlers[i] = value; ups++; } }\n"
        + "  public int Ups { get { return ups; } }\n"
        + "  public virtual int Open { get; set; }\n"
        + "}\n"
        + "public struct Sv { int v; public int Level { get { return v; } set { v = value; } } }\n"
        + "public struct SvCount { int v; int sets; public int Level { get { return v; } set { v = value; sets++; } } public int Sets { get { return sets; } } }\n"
        + "public sealed class Holder { public Sv Inner; }\n";

    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += 4; return m.Level == 7; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level -= 4; return m.Level == -1; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level *= 4; return m.Level == 12; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level++; return m.Level == 4; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); --m.Level; return m.Level == 2; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 3); return m.Level++; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 4); return ++m.Level; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 5); return m.Level += 2; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m.Level += 1; return m.Ups == 1; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += (m.Level = 10); return m.Level == 13; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += m.Level; return m.Level == 6; }"
    )]
    [TestCase(
        "public bool M(Meter a, Meter c) { Contract.Requires(a != null && c != null && a != c && a.Level == 1 && c.Level == 100); Contract.Ensures(Contract.Result<bool>()); var p = a; p.Level += (p = c).Level; return a.Level == 101 && c.Level == 100; }"
    )]
    [TestCase(
        "static Meter Same(Meter m) { return m; } public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); Same(m).Level += 4; return m.Level == 7; }"
    )]
    [TestCase(
        "int w; public int Lv { get { return w; } set { w = value; } } public bool M() { Contract.Ensures(Contract.Result<bool>()); Lv = 1; Lv += 2; Lv++; return Lv == 4; }"
    )]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.Level++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m, int x) { Contract.Requires(m != null); m.Level += x; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.DoubleLevel += 1.0; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.DoubleLevel++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.NativeLevel++; }")]
    [TestCase("public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m[0] += (System.Action?)null; return m.Ups == 1; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level += 1; return s.Level == 1; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level = 1; s.Level += 2; return s.Level == 3; }")]
    [TestCase("public bool M(Sv s) { Contract.Requires(s.Level == 5); Contract.Ensures(Contract.Result<bool>()); s.Level += 1; return s.Level == 6; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new SvCount(); s.Level = 1; s.Level += 2; return s.Level == 3 && s.Sets == 2; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level = 1; var r = s.Level++; return r == 1 && s.Level == 2; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level = 1; ++s.Level; return s.Level == 2; }")]
    public async Task AMutatedPropertyStoresWhatTheOperatorComputed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(4733, nameof(WorkerClaimOutcome.Proven))]
    [TestCase(5733, nameof(WorkerClaimOutcome.Refuted))]
    [TestCase(4723, nameof(WorkerClaimOutcome.Refuted))]
    [TestCase(4732, nameof(WorkerClaimOutcome.Refuted))]
    public async Task ASourceCallPreservesThePostfixValueAndCountsEachAccessor(int expected, string outcome)
    {
        var result = await ResultAsync($$"""
            int data, reads, writes;
            public int Count { get { reads++; return data; } set { writes++; data = value; } }
            int Advance() { var before = Count++; Count += 2; return before; }
            public int M()
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                reads = 0;
                writes = 0;
                Count = 4;
                var old = Advance();
                return old * 1000 + Count * 100 + reads * 10 + writes;
            }
            """);

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase(322, nameof(WorkerClaimOutcome.Proven))]
    [TestCase(131, nameof(WorkerClaimOutcome.Refuted))]
    public async Task ASourceCallStoresThroughTheReceiverBeforeReassignment(int expected, string outcome)
    {
        var result = await ResultAsync($$"""
            static void Add(Meter a, Meter b) { var p = a; p.Level += (p = b).Level; }
            public int M()
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                var a = new Meter();
                var b = new Meter();
                a.Level = 1;
                b.Level = 2;
                Add(a, b);
                return a.Level * 100 + b.Level * 10 + a.Ups;
            }
            """);

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null); Contract.Ensures(Contract.Result<bool>()); var o = m.Open; m.Open += 1; return m.Open == o + 1; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += 4; return m.Level == 8; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 4); return m.Level++; }"
    )]
    [TestCase(
        "public int M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<int>() == 3); return ++m.Level; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Level == 3); Contract.Ensures(Contract.Result<bool>()); m.Level += (m.Level = 10); return m.Level == 20; }"
    )]
    [TestCase(
        "public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m.Level += 1; return m.Ups == 2; }"
    )]
    [TestCase(
        "public bool M(Meter a, Meter c) { Contract.Requires(a != null && c != null && a != c && a.Level == 1 && c.Level == 100); Contract.Ensures(Contract.Result<bool>()); var p = a; p.Level += (p = c).Level; return c.Level == 101; }"
    )]
    [TestCase("[DoesNotThrow] public void M(Meter m) { m.Level++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { m.Open += 1; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); checked { m.Level++; } }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.Open++; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { m.DoubleLevel += 1.0; }")]
    [TestCase("public bool M(Meter m) { Contract.Requires(m != null); Contract.Ensures(Contract.Result<bool>()); var o = m.DoubleLevel; m.DoubleLevel += 1.0; return m.DoubleLevel == o; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); m.DecimalLevel += 1.0m; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m, decimal y) { Contract.Requires(m != null); m.DecimalLevel /= y; }")]
    [TestCase("[DoesNotThrow] public void M(Meter m) { Contract.Requires(m != null); checked { m.NativeLevel++; } }")]
    [TestCase("[DoesNotThrow] public void M(Meter m, System.Action cb) { Contract.Requires(m != null && cb != null); m[0] += cb; }")]
    [TestCase("public bool M(Meter m) { Contract.Requires(m != null && m.Ups == 0); Contract.Ensures(Contract.Result<bool>()); m[0] += (System.Action?)null; return m.Ups == 2; }")]
    [TestCase("public bool M() { Contract.Ensures(Contract.Result<bool>()); var h = new Holder(); h.Inner.Level = 1; h.Inner.Level += 2; return h.Inner.Level == 3; }")]
    public async Task AMutatedPropertyIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "int w; public int Lv { get { return w; } set { w = value; } } public bool M() { Contract.Ensures(Contract.Result<bool>()); Lv = 1; Lv += 2; return Lv == 3; }"
    )]
    public async Task AMutatedPropertyOfAStructThisIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, "public struct C { ");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public bool M() { Contract.Ensures(Contract.Result<bool>()); var s = new Sv(); s.Level = 1; s.Level += 2; return s.Level == 4; }"
    )]
    [TestCase(
        "public int M(Sv s) { Contract.Requires(s.Level == 5); Contract.Ensures(Contract.Result<int>() == 7); s.Level += 1; return s.Level; }"
    )]
    public async Task AStructPropertyMutationRefutesTheWrongClaim(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string container = "public sealed class C { ")
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + container + member + " }\n");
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
