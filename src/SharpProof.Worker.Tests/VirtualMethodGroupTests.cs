using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class VirtualMethodGroupTests
{
    private const string Types =
        "using System;\nusing System.Runtime.InteropServices;\nusing SharpProof.Attributes;\n"
        + "public static class Host { public static void Run(Action action) { action(); } public static void Keep(Action action) { } }\n"
        + "public class Base { public int Count; public virtual void Bump() { } }\n"
        + "public sealed class Derived : Base { public override void Bump() { Count++; } }\n"
        + "public abstract class Shape { public int Count; public abstract void Grow(); }\n"
        + "public interface ICounter { int Count { get; set; } void Bump(); void Twice() { Count += 2; } sealed void Fixed() { } }\n"
        + "public sealed class Counter : ICounter { public int Count { get; set; } public void Bump() { Count++; } }\n";

    private const string Members =
        "public int Calls; public Base Next() { Calls++; return new Derived(); } "
        + "public Action Pick(Base box, bool b) { if (b) { return null; } return box.Bump; } ";

    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Base b = new Derived(); Action a = b.Bump; a(); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Base b = new Derived(); Host.Run(b.Bump); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Base(); Host.Run(b.Bump); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M(Shape s) { Contract.Requires(s != null && s.Count == 0); Contract.Ensures(Contract.Result<int>() == 0); Host.Run(s.Grow); return s.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); ICounter c = new Counter(); Host.Run(c.Bump); return c.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); ICounter c = new Counter(); Host.Run(c.Twice); return c.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Base b = new Derived(); Host.Keep(b.Bump); b.Count = 0; Console.WriteLine(); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); Base b = new Derived(); Action a = b.Bump; return b.Count; }",
        "Proven"
    )]
    [TestCase(
        "public bool M() { Contract.Ensures(Contract.Result<bool>()); Base b = new Derived(); Action x = b.Bump, y = b.Bump; return x == y; }",
        "Unknown"
    )]
    [TestCase(
        "public bool M() { Contract.Ensures(!Contract.Result<bool>()); Base b = new Derived(); Action x = b.Bump, y = b.Bump; return x == y; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 1); Calls = 0; Action a = Next().Bump; return Calls; }",
        "Proven"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 2); Calls = 0; Action a = Next().Bump; return Calls; }",
        "Refuted"
    )]
    [TestCase(
        "public bool M(Base x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<bool>()); return Pick(x, false) == null; }",
        "Refuted"
    )]
    [TestCase(
        "public bool M(Base x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<bool>()); return Pick(x, true) == null; }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public Action M(Base b) { return b.Bump; }", "Refuted")]
    [TestCase("[DoesNotThrow] public Action M(Base b) { return new Action(b.Bump); }", "Refuted")]
    [TestCase("[DoesNotThrow] public Action M(ICounter c) { return c.Bump; }", "Unknown")]
    [TestCase("[DoesNotThrow] public Action M(Base b) { Contract.Requires(b != null); return b.Bump; }", "Proven")]
    [TestCase("[DoesNotThrow] public int M() { Base b = null; Action a = b.Bump; return 1; }", "Unknown")]
    [TestCase(
        "[DoesNotThrow] public Action M() { Base b = null; try { return b.Bump; } catch (NullReferenceException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Action M() { Base b = null; try { return b.Bump; } catch (ArgumentException) { return null; } }",
        "Refuted"
    )]
    [TestCase(
        "[DoesNotThrow] public Action M() { ICounter c = null; try { return c.Twice; } catch (ArgumentException) { return null; } }",
        "Refuted"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<string> M() { object o = null; try { return o.ToString; } catch (NullReferenceException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Action M() { ICounter c = null; try { return c.Fixed; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Action M() { ICounter c = null; try { return c.Fixed; } catch (NullReferenceException) { return null; } }",
        "Refuted"
    )]
    [TestCase("[EnforcePure] public Action M(Base b) { Contract.Requires(b != null); return b.Bump; }", "Proven")]
    [TestCase("[ZeroAllocations] public Action M(Base b) { Contract.Requires(b != null); return b.Bump; }", "Refuted")]
    [TestCase("[EnforcePure] public Action M(ICounter c) { Contract.Requires(c != null); return c.Bump; }", "Unknown")]
    [TestCase("[DoesNotThrow] public Action M(ICounter c) { Contract.Requires(c != null); return c.Bump; }", "Unknown")]
    [TestCase("[DoesNotThrow] public Action M() { return ((ICounter)new Counter()).Bump; }", "Proven")]
    public async Task ClaimsOverADelegateOfADispatchedMethod(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + Members + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
