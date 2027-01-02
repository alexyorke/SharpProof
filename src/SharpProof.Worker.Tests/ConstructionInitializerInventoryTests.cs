using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// One member-initializer inventory serves a root constructor, new, and the
// implicit or declared links of a constructor chain: at most one part may
// depend on order, and constant stores to distinct fields commute with it.
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ConstructionInitializerInventoryTests
{
    private const string Types = """
        using System;
        using SharpProof.Attributes;
        public partial class Config { public int Retries = 3; }
        public partial class Config { public int Timeout { get; set; } = 30; }
        public class Derived : Config { public int Extra = 4; }
        public class DeclaredDerived : Config { public int Extra; public DeclaredDerived(int extra) { Extra = extra; } }
        public partial class Declared { public int A = 1; public Declared(int b) { B = b; } }
        public partial class Declared { public int B = 2; public int C = 3; }
        public partial class Chained { public int A = 1; public Chained() : this(5) { } }
        public partial class Chained { public int B = 2; public Chained(int a) { A = a; } }
        public partial class Mixed { public int A = Next(4); public static int Next(int n) => n + 1; }
        public partial class Mixed { public int B = 2; public string S = "x"; }
        public partial struct Pair { public int A = 1; public Pair(int c) { C = c; } }
        public partial struct Pair { public int B = 2; public int C = 3; }
        public class Notifier { public event Action Changed = delegate { }; public int N = 1; public bool Silent => Changed == null; }
        public class Quiet { public event Action Changed = null; public int N = 1; public bool Silent => Changed == null; }
        public static class Log { public static int Count; public static int Touch() { Count++; return Count; } public static int Set(int n) { Count = n; return n; } public static int Fail(Exception e) { throw e; } }
        public partial class Ordered { public int A = Log.Touch(); }
        public partial class Ordered { public int B = Log.Touch(); }
        public partial class Faulting { public int A = Divide(0); public static int Divide(int by) => 1 / by; }
        public partial class Faulting { public int B = 2; }
        public partial class Racing { public int A = Log.Set(1); }
        public partial class Racing { public int B = Log.Set(2); }
        public partial class RacingFaults { public int A = Log.Fail(new ArgumentException()); }
        public partial class RacingFaults { public int B = Log.Fail(new InvalidOperationException()); }
        public partial class MarkThenFail { public int A = Log.Set(1); }
        public partial class MarkThenFail { public int B = Log.Fail(new InvalidOperationException()); }
        public class Hook { public Hook() { Init(); } public virtual void Init() { } }
        public partial class Hooked : Hook { public int A = 1; public override void Init() { A = 9; B = 9; } }
        public partial class Hooked { public int B = 2; }
        public partial class Nested { public Config Inner = new Config(); }
        public partial class Nested { public int N = 6; }
        public partial record Rec { public int A = 1; }
        public partial record Rec { public int B = 2; }
        public partial class Captured(int x) { public int A = x; }
        public partial class Captured { public int B = 2; }
        public class LoudEvent { public event Action Changed = Make(); public int N = 1; static Action Make() { Log.Count++; return null; } }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public partial class Overlap { [System.Runtime.InteropServices.FieldOffset(0)] public int A = 1; }
        public partial class Overlap { [System.Runtime.InteropServices.FieldOffset(0)] public int B = 2; }

        """;

    [TestCase("var c = new Config(); return c.Retries == 3 && c.Timeout == 30;")]
    [TestCase("var d = new Derived(); return d.Retries == 3 && d.Extra == 4;")]
    [TestCase("var d = new DeclaredDerived(7); return d.Retries == 3 && d.Extra == 7;")]
    [TestCase("var d = new Declared(9); return d.A == 1 && d.B == 9 && d.C == 3;")]
    [TestCase("var c = new Chained(); return c.A == 5 && c.B == 2;")]
    [TestCase("var m = new Mixed(); return m.A == 5 && m.B == 2;")]
    [TestCase("var p = new Pair(8); return p.A == 1 && p.B == 2 && p.C == 8;")]
    [TestCase("var n = new Nested(); return n.Inner.Retries == 3 && n.N == 6;")]
    [TestCase("var c = new Config { Retries = 8 }; return c.Retries == 8 && c.Timeout == 30;")]
    [TestCase("return new Notifier().N == 1;")]
    [TestCase("return new Quiet().N == 1;")]
    public async Task ConstructedStateIsProven(string body)
    {
        var claim = await VerifyAsync(null, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("var c = new Config(); return c.Retries == 30;")]
    [TestCase("var c = new Config(); var other = c; other.Retries = 0; return c.Retries == 3;")]
    [TestCase("var d = new Declared(9); return d.B == 2;")]
    [TestCase("var c = new Chained(); return c.A == 1;")]
    [TestCase("var p = new Pair(8); var q = p; q.A = 0; return q.A == p.A;")]
    [TestCase("var o = new Ordered(); return o.A < o.B;")]
    [TestCase("var o = new Ordered(); return o.B < o.A;")]
    [TestCase("var before = Log.Count; _ = new Ordered(); return Log.Count == before;")]
    [TestCase("_ = new Racing(); return Log.Count == 2;")]
    [TestCase("_ = new Racing(); return Log.Count == 1;")]
    [TestCase("try { _ = new RacingFaults(); } catch (ArgumentException) { return true; } catch (InvalidOperationException) { return false; } return true;")]
    [TestCase("try { _ = new RacingFaults(); } catch (ArgumentException) { return false; } catch (InvalidOperationException) { return true; } return true;")]
    [TestCase("Log.Count = 0; try { _ = new MarkThenFail(); } catch (InvalidOperationException) { } return Log.Count == 1;")]
    [TestCase("Log.Count = 0; try { _ = new MarkThenFail(); } catch (InvalidOperationException) { } return Log.Count == 0;")]
    [TestCase("return new Hooked().A == 1;")]
    [TestCase("return new Hooked().B == 2;")]
    [TestCase("var c = new Config { Retries = 8 }; return c.Retries == 3;")]
    [TestCase("var r = new Rec { B = 7 }; var s = r with { A = 3 }; return s.B == 2;")]
    [TestCase("var r = new Rec { B = 7 }; var s = r with { A = 3 }; return s.A == 1;")]
    [TestCase("return new Captured(5).A == 0;")]
    [TestCase("var hit = false; try { _ = new Faulting(); } catch (DivideByZeroException) { hit = true; } return !hit;")]
    [TestCase("return new Overlap().A == 1;")]
    [TestCase("return new Overlap().B == 2 && new Overlap().A == 1;")]
    [TestCase("var before = Log.Count; _ = new LoudEvent(); return Log.Count == before;")]
    [TestCase("return new Notifier().Silent;")]
    [TestCase("var q = new Quiet(); q.Changed += static () => { }; return q.Silent;")]
    public async Task FalseOrOrderDependentStateIsNotProven(string body)
    {
        var claim = await VerifyAsync(null, body);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[DoesNotThrow]", "_ = new Config();", true)]
    [TestCase("[DoesNotThrow]", "_ = new Mixed();", true)]
    [TestCase("[DoesNotThrow]", "_ = new Faulting();", false)]
    [TestCase("[DoesNotThrow]", "_ = new RacingFaults();", false)]
    [TestCase("[DoesNotThrow]", "_ = new MarkThenFail();", false)]
    [TestCase("[EnforcePure]", "_ = new Config();", true)]
    [TestCase("[EnforcePure]", "_ = new Ordered();", false)]
    [TestCase("[EnforcePure]", "_ = new LoudEvent();", false)]
    public async Task EffectsAndFaultsOfTheInventoryAreKept(string attribute, string body, bool proven)
    {
        var claim = await VerifyAsync(attribute, body);

        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]", "Next(4)", true)]
    [TestCase("[DoesNotThrow]", "1 / Next(-1)", false)]
    public async Task RootStructConstructorKeepsTheEffectfulPart(string attribute, string value, bool proven)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public partial struct Subject { public int A = "
                + value
                + "; public static int Next(int n) => n + 1; } public partial struct Subject { public int B = 2; "
                + attribute
                + " public Subject(int c) { } }"
        );

        var claim = await VerifySingleAsync(project, null);

        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string? attribute, string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var postcondition = attribute == null;
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + "public static class Subject { "
                + (postcondition ? "public static bool Target() { Contract.Ensures(Contract.Result<bool>()); " : attribute + " public static void Target() { ")
                + body
                + " } }"
        );
        return await VerifySingleAsync(project, postcondition ? WorkerClaimKind.Postcondition : null);
    }

    private static async Task<WorkerClaimResult> VerifySingleAsync(ShadowTestProject project, WorkerClaimKind? kind)
    {
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(item => kind == null || item.Kind == kind);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
