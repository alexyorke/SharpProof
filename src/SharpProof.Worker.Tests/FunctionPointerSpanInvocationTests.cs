using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class FunctionPointerSpanInvocationTests
{
    [TestCase(
        "public static int M(delegate*<System.Span<int>, void> cb, System.Span<int> s) { Contract.Ensures(Contract.Result<int>() == 5); int n = 5; cb(s); return n; }"
    )]
    [TestCase(
        "public static int M(delegate*<System.Span<int>> cb) { Contract.Ensures(Contract.Result<int>() == 5); _ = cb(); return 5; }"
    )]
    [TestCase(
        "public static int M(delegate*<int[][], void> cb, int[][] d) { Contract.Ensures(Contract.Result<int>() == 5); int n = 5; cb(d); return n; }"
    )]
    public async Task RefLikeAndJaggedFunctionPointerCallsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(delegate*<System.Span<int>, void> cb) { Contract.Ensures(Contract.Result<int>() == 42); System.Span<int> s = stackalloc int[1]; s[0] = 42; cb(s); return s[0]; }"
    )]
    [TestCase(
        "public static int M(delegate*<System.Span<int>> cb) { Contract.Ensures(Contract.Result<int>() == 0); return cb().Length; }"
    )]
    public async Task RefLikeFunctionPointerEffectsAreNotProvenAway(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var source = "using SharpProof.Attributes;\npublic static unsafe class C { " + member + " }\n";
        var compilation = TestCompilation.Create(
            "FunctionPointerSpanSubject",
            [("Subject.cs", source)],
            allowUnsafe: true
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
