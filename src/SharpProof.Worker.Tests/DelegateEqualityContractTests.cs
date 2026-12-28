using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateEqualityContractTests
{
    [TestCase("Contract.Requires(first == second); Contract.Ensures(object.ReferenceEquals(first, second));")]
    [TestCase("Contract.Requires(!object.ReferenceEquals(first, second)); Contract.Ensures(first != second);")]
    public async Task DelegateContractsCannotAssumeReferenceIdentity(string contracts)
    {
        System.ArgumentNullException.ThrowIfNull(contracts);

        var result = await VerifyAsync("System.Action first, System.Action second", contracts + " return 0;", "int");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("value == null")]
    [TestCase("null == value")]
    [TestCase("value != null")]
    [TestCase("null != value")]
    public async Task DelegateNullComparisonsRemainAvailableInBodiesAndClauses(string expression)
    {
        System.ArgumentNullException.ThrowIfNull(expression);

        var result = await VerifyAsync(
            "System.Action value",
            "Contract.Ensures(Contract.Result<bool>() == (" + expression + ")); return " + expression + ";",
            "bool"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ObjectComparisonsStillUseReferenceIdentity()
    {
        var result = await VerifyAsync(
            "object first, object second",
            "Contract.Ensures(Contract.Result<bool>() == object.ReferenceEquals(first, second)); return first == second;",
            "bool"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task SourceOperatorWithOneDelegateOperandKeepsItsOwnSemantics()
    {
        const string widget =
            "public sealed class Widget { public static bool operator ==(Widget a, System.Action b) => true; "
            + "public static bool operator !=(Widget a, System.Action b) => false; "
            + "public override bool Equals(object value) => false; public override int GetHashCode() => 0; } ";
        var result = await VerifyAsync(
            "Widget first, System.Action second",
            "Contract.Ensures(Contract.Result<bool>()); return first == second;",
            "bool",
            widget
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string parameters, string body, string resultType, string support = "")
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(resultType);
        System.ArgumentNullException.ThrowIfNull(support);
        var source =
            "using SharpProof.Attributes; "
            + support
            + "public static class C { public static "
            + resultType
            + " M("
            + parameters
            + ") { "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
