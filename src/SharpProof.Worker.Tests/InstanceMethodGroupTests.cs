using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `value.M` used as a delegate makes a new delegate over the value, which is
// evaluated once, at the conversion. A null value throws ArgumentException
// there, and running the delegate is an unknown call.
[TestFixture]
public sealed class InstanceMethodGroupTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public static class Host { public static void Run(Action action) { action(); } public static void Keep(Action action) { } }\n"
        + "public sealed class Box { public int Count; public void Bump() { Count++; } }\n"
        + "public sealed class Initialized { static readonly int Seed = Console.Read(); public int Count; public void Bump() { Count++; } }\n";

    private const string Members =
        "public int Calls; public Box Next() { Calls++; return new Box(); } "
        + "public Action Pick(Box box, bool b) { if (b) { return null; } return box.Bump; } ";

    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Box(); Action a = b.Bump; a(); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Box(); Host.Run(b.Bump); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Box(); Host.Keep(b.Bump); b.Count = 0; Console.WriteLine(); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Box(); Action a = b.Bump; return b.Count; }",
        "Proven"
    )]
    // The type of this receiver runs an initializer that is not modeled, so the delegate's target is not bound.
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 0); var b = new Initialized(); Host.Keep(b.Bump); b.Count = 0; Console.WriteLine(); return b.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public int M(Box x) { Contract.Requires(x != null && x.Count == 0); Contract.Ensures(Contract.Result<int>() == 0); var b = x; Action a = b.Bump; b = new Box(); a(); return x.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public bool M() { Contract.Ensures(Contract.Result<bool>()); var b = new Box(); Action x = b.Bump, y = b.Bump; return x == y; }",
        "Unknown"
    )]
    [TestCase(
        "public bool M() { Contract.Ensures(!Contract.Result<bool>()); var b = new Box(); Action x = b.Bump, y = b.Bump; return x == y; }",
        "Unknown"
    )]
    // The receiver is evaluated exactly once, when it is converted.
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 1); Calls = 0; Action a = Next().Bump; return Calls; }",
        "Proven"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 2); Calls = 0; Action a = Next().Bump; return Calls; }",
        "Refuted"
    )]
    // A source callee returns the delegate under a branch.
    [TestCase(
        "public bool M(Box x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<bool>()); return Pick(x, false) == null; }",
        "Refuted"
    )]
    [TestCase(
        "public bool M(Box x) { Contract.Requires(x != null); Contract.Ensures(Contract.Result<bool>()); return Pick(x, true) == null; }",
        "Proven"
    )]
    // A null receiver throws at the conversion, and the exception is ArgumentException.
    [TestCase("[DoesNotThrow] public Action M() { Box b = null; return b.Bump; }", "Refuted")]
    [TestCase("[DoesNotThrow] public Action M(Box b) { return b.Bump; }", "Refuted")]
    [TestCase("[DoesNotThrow] public Action M(Box b) { Contract.Requires(b != null); return b.Bump; }", "Proven")]
    [TestCase("[DoesNotThrow] public int M() { Box b = null; Action a = b.Bump; return 1; }", "Unknown")]
    [TestCase(
        "[DoesNotThrow] public Action M() { Box b = null; try { return b.Bump; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Action M() { Box b = null; try { return b.Bump; } catch (NullReferenceException) { return null; } }",
        "Refuted"
    )]
    // An argument's constructor may be erased with its check, so its failure is not certain.
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 1); Box b = null; try { Host.Keep(b.Bump); } catch (ArgumentException) { return 1; } return 0; }",
        "Unknown"
    )]
    [TestCase("[EnforcePure] public Action M(Box b) { Contract.Requires(b != null); return b.Bump; }", "Proven")]
    [TestCase("[ZeroAllocations] public Action M(Box b) { Contract.Requires(b != null); return b.Bump; }", "Refuted")]
    public async Task ClaimsOverADelegateOfAnotherReceiver(string member, string outcome)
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
