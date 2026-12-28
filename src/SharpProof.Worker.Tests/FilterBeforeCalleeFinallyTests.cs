using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The CLR runs a caller's exception filter before the finally blocks of the
// frames it is leaving, so a filter and its handler see those blocks in that
// order: filter first, finally second, handler third.
[TestFixture]
public sealed class FilterBeforeCalleeFinallyTests
{
    private const string Ref =
        "static void Thrower(ref int y) { try { y = 1; throw new System.InvalidOperationException(); } finally { y = 2; } } ";
    private const string Field =
        "static int F; static void ThrowerF() { try { F = 1; throw new System.InvalidOperationException(); } finally { F = 2; } } ";

    [TestCase(
        Ref
            + "public static int Target() { Contract.Ensures(Contract.Result<int>() != 2); int y = 0; try { Thrower(ref y); } catch (System.Exception) when (y == 1) { return y; } return 0; }"
    )]
    [TestCase(
        Ref
            + "public static int Target() { Contract.Ensures(Contract.Result<int>() == 0); int y = 0; try { Thrower(ref y); } catch (System.Exception) when (y == 1) { return 5; } return 0; }"
    )]
    [TestCase(
        "public static int Target() { Contract.Ensures(Contract.Result<int>() != 2); int y = 0; try { try { y = 1; throw new System.InvalidOperationException(); } finally { y = 2; } } catch (System.Exception) when (y == 1) { return y; } return 0; }"
    )]
    [TestCase(
        Field
            + "public static int Target() { Contract.Ensures(Contract.Result<int>() == 0); F = 0; try { ThrowerF(); } catch (System.Exception) when (F == 1) { return 5; } return 0; }"
    )]
    [TestCase(
        Field
            + "public static int Target() { Contract.Ensures(Contract.Result<int>() != 2); F = 0; try { ThrowerF(); } catch (System.Exception) when (F == 1) { return F; } return 0; }"
    )]
    public async Task AFalseClaimIsNotProven(string member)
    {
        Assert.That(await OutcomeAsync(member), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(
        "public sealed class N { public event System.Action Changed; [EffectContract(SharpProofEffect.None, Complete = true)] public bool M() => Changed != null; }"
    )]
    [TestCase(
        "public sealed class N(string name) { [EffectContract(SharpProofEffect.None, Complete = true)] public bool M() => name != null; }"
    )]
    [TestCase(
        "public sealed class N { private string _name; [EffectContract(SharpProofEffect.None, Complete = true)] public bool M() => _name != null; }"
    )]
    public async Task AStateReadIsNotProvenEffectFree(string member)
    {
        Assert.That(await OutcomeAsync(member), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task AFilterInABodyWithoutCallsKeepsWhatItLearned()
    {
        Assert.That(
            await OutcomeAsync(
                "public static int Target() { Contract.Ensures(Contract.Result<int>() != 2); int y = 0; try { y = 1; throw new System.InvalidOperationException(); } catch (System.Exception) when (y == 1) { return y; } }"
            ),
            Is.EqualTo(WorkerClaimOutcome.Proven)
        );
    }

    private static async Task<WorkerClaimOutcome> OutcomeAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes;\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), response.FailureReason.ToString());
        return response.ClaimResults.Single().Outcome;
    }
}
