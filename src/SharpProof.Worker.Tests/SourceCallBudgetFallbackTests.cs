using System.Text;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceCallBudgetFallbackTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";
    private const int Depth = 10;

    private static string Chain(string leaf, string requires = "")
    {
        ArgumentNullException.ThrowIfNull(leaf);
        ArgumentNullException.ThrowIfNull(requires);
        var members = new StringBuilder("public static int L0(int x) { ").Append(leaf).Append(" return x + 1; } ");
        for (var level = 1; level <= Depth; level++)
        {
            members
                .Append("public static int L")
                .Append(level)
                .Append("(int x) { return L")
                .Append(level - 1)
                .Append("(L")
                .Append(level - 1)
                .Append("(x)); } ");
        }
        return members
            .Append("public static int Big(int x) { ")
            .Append(requires)
            .Append(" return L")
            .Append(Depth)
            .Append("(x); }")
            .ToString();
    }

    [Test]
    public async Task FilteredSourcePipelinePreservesBothTheResultAndTheFaultPath()
    {
        var stages = "public static int Stage0(int divisor) => 120 / divisor; " +
            string.Join(" ", Enumerable.Range(1, 14).Select(index =>
                $"public static int Stage{index}(int divisor) => Stage{index - 1}(divisor);"));
        var response = await VerifyAsync(stages + """
            public static int M(int divisor)
            {
                Contract.Ensures(Contract.Result<int>() == (divisor == 0 ? -1 : 120 / divisor));
                Contract.Ensures(Contract.Result<int>() == (divisor == 0 ? 0 : 120 / divisor));
                try { return Stage14(divisor); }
                catch (DivideByZeroException) when (divisor == 0) { return -1; }
            }
            """);
        var outcomes = response.Manifest.Claims
            .Where(static claim => claim.Kind == WorkerClaimKind.Postcondition && claim.CallableId.Contains("C.M", StringComparison.Ordinal))
            .OrderBy(static claim => claim.Ordinal)
            .Select(claim => response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome);
        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven, WorkerClaimOutcome.Refuted }));
    }

    [Test]
    public async Task AnUnmodeledTailCannotHideAFilteredMutation()
    {
        var result = await ResultAsync("""
            static int Counter;
            static int Update(int x, object rows)
            {
                Counter = x;
                return ((int[][])rows)[0][0];
            }
            [EnforcePure] public static int M(int x, object rows)
            {
                try { return Update(x, rows); }
                catch (DivideByZeroException) when (x == 0) { return -1; }
            }
            """);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static readonly string Pure = Chain("");
    private static readonly string Writes = "public static int Counter; " + Chain("Counter = x;");
    private static readonly string Throws = Chain("if (x == 7) { throw new InvalidOperationException(); }");
    private static readonly string Required = Chain("", "Contract.Requires(x > 0);");

    [Test]
    public async Task ACallerClaimThatDoesNotReadTheCallIsProven()
    {
        var result = await ResultAsync(
            Pure + " public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); Big(x); return x; }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task TheCallResultIsNotProven()
    {
        var result = await ResultAsync(
            Pure
                + " public static int M(int x) { Contract.Requires(x >= 0 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1024); return Big(x); }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AWritingCalleeIsNotProvenPure()
    {
        var result = await ResultAsync(Writes + " [EnforcePure] public static int M(int x) { return Big(x); }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AThrowingCalleeIsNotProvenThrowFree(bool guarded)
    {
        var call = guarded ? "if (x != 7) { Big(x); }" : "Big(x);";
        var result = await ResultAsync(Throws + " [DoesNotThrow] public static int M(int x) { " + call + " return 0; }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AViolatedCalleePreconditionIsStillRefuted()
    {
        var result = await CallPreconditionAsync("-1");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task ASatisfiedCalleePreconditionIsProven()
    {
        var result = await CallPreconditionAsync("1");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> CallPreconditionAsync(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var response = await VerifyAsync(Required + " public static int M() { return Big(" + argument + "); }");
        var claims = response
            .Manifest.Claims.Where(static claim =>
                claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            )
            .ToArray();
        Assert.That(claims, Has.Length.EqualTo(1));
        return response.ClaimResults.Single(result => result.ClaimId == claims[0].ClaimId);
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + members + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        return response;
    }

    private static async Task<WorkerClaimResult> ResultAsync(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var response = await VerifyAsync(members);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
