using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class EnumArithmeticTests
{
    private const string Meter =
        "public sealed class Meter { public Port Stored; public Port State { get { return Port.Last; } set { Stored = value; } } } ";

    [TestCase("public static Port M(Port p) { Contract.Ensures(Contract.Result<Port>() == p + 1); var next = p; next++; return next; }", true)]
    [TestCase("public static Port M(Port p) { Contract.Ensures(Contract.Result<Port>() == p + 1); var next = p; next--; return next; }", false)]
    [TestCase("[DoesNotThrow] public static Port M(Port p) { Contract.Requires(p != Port.Last); return checked(p += 1); }", true)]
    [TestCase("[DoesNotThrow] public static Port M(Port p) => checked(p += 1);", false)]
    [TestCase("[DoesNotThrow] public static Port? M(Port? p) { Contract.Requires(!p.HasValue); return checked(p + 1); }", true)]
    [TestCase("[DoesNotThrow] public static Port? M(Port? p) => checked(p + 1);", false)]
    [TestCase(
        Meter + "public static bool M(Meter m) { Contract.Requires(m != null && m.Stored == Port.First); "
        + "Contract.Ensures(Contract.Result<bool>()); m.State += 1; return m.Stored == 0; }", true)]
    [TestCase(
        Meter + "public static bool M(Meter m) { Contract.Requires(m != null && m.Stored == Port.First); "
        + "Contract.Ensures(Contract.Result<bool>()); m.State += 1; return m.Stored == Port.First; }", false)]
    public async Task UnderlyingWidthAndPresenceDetermineTheProof(string member, bool proven)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public enum Port : byte { First = 1, Last = 255 } public static class C { " + member + " }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }
}
