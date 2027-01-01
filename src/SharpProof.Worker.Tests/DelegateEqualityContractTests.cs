using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateEqualityContractTests
{
    [TestCase("System.Func<string>", "System.Func<object>")]
    [TestCase("System.Action<object>", "System.Action<string>")]
    [TestCase("Reader<string>", "Reader<object>")]
    public async Task VariantDelegateViewsPreserveIdentityUntilReassignment(string source, string target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        const string declaration = "public delegate T Reader<out T>(); ";
        const string check = "return object.ReferenceEquals(input, view);";
        var parameters = source + " input";
        var conversion = target + " view = input; ";
        var identity = await VerifyAsync(
            parameters,
            "Contract.Ensures(Contract.Result<bool>()); " + conversion + check,
            "bool",
            declaration
        );
        Assert.That(identity.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), identity.Reason.ToString());

        var mutated = await VerifyAsync(
            parameters,
            "Contract.Requires(input != null); Contract.Ensures(Contract.Result<bool>()); " + conversion + "input = null; " + check,
            "bool",
            declaration
        );
        Assert.That(mutated.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), mutated.Reason.ToString());
    }

    [TestCase("Contract.Requires(first == second); Contract.Ensures(object.ReferenceEquals(first, second));")]
    [TestCase("Contract.Requires(!object.ReferenceEquals(first, second)); Contract.Ensures(first != second);")]
    public async Task DelegateContractsCannotAssumeReferenceIdentity(string contracts)
    {
        ArgumentNullException.ThrowIfNull(contracts);

        var result = await VerifyAsync("System.Action first, System.Action second", contracts + " return 0;", "int");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("a == a", "Contract.Result<bool>()")]
    [TestCase("a != a", "!Contract.Result<bool>()")]
    [TestCase("a == b", "Contract.Result<bool>()", "object.ReferenceEquals(a, b)")]
    [TestCase("a == b", "!Contract.Result<bool>()", "a == null && b != null")]
    [TestCase("a != b", "Contract.Result<bool>()", "a != null && b == null")]
    [TestCase("a == b", "Contract.Result<bool>()", "a == null && b == null")]
    [TestCase("a == (a = null)", "!Contract.Result<bool>()", "a != null")]
    public async Task DelegateComparisonsPreserveIdentityAndNullSemantics(string expression, string claim, string requires = "true")
    {
        var result = await VerifyAsync(
            "System.Action a, System.Action b",
            "Contract.Requires(" + requires + "); Contract.Ensures(" + claim + "); return " + expression + ";",
            "bool"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("a == b", "!Contract.Result<bool>()")]
    [TestCase("a != b", "Contract.Result<bool>()")]
    public async Task DistinctReferencesCanHaveMatchingInvocationLists(string expression, string claim)
    {
        var result = await VerifyAsync(
            "System.Action a, System.Action b",
            "Contract.Requires(a != null && b != null && !object.ReferenceEquals(a, b)); "
                + "Contract.Ensures(" + claim + "); return " + expression + ";",
            "bool"
        );
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("value == null")]
    [TestCase("null == value")]
    [TestCase("value != null")]
    [TestCase("null != value")]
    public async Task DelegateNullComparisonsRemainAvailableInBodiesAndClauses(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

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
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(resultType);
        ArgumentNullException.ThrowIfNull(support);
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
