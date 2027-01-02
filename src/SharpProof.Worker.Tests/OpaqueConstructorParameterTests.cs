using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class OpaqueConstructorParameterTests
{
    private const string Header = "using SharpProof.Attributes;\n";

    [Test]
    public async Task UnrelatedValueIsProvenAcrossMetadataConstructorWithOutParameter()
    {
        var result = await ResultAsync(
            "public static int M(System.Span<char> buffer, int x) { "
            + "Contract.Requires(x > -100 && x < 100); "
            + "Contract.Ensures(Contract.Result<int>() == x + 1); "
            + "_ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out bool _); "
            + "return x + 1; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task OutLocalIsNotProvenUnchangedAcrossMetadataConstructor()
    {
        var result = await ResultAsync(
            "public static bool M(System.Span<char> buffer) { "
            + "Contract.Ensures(Contract.Result<bool>()); "
            + "bool success = true; "
            + "_ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out success); "
            + "return success; }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task OutLocalIsNotProvenInsideProtectedRegionAcrossMetadataConstructor()
    {
        var result = await ResultAsync(
            "public static bool M(System.Span<char> buffer) { "
            + "Contract.Ensures(Contract.Result<bool>()); "
            + "bool success = true; "
            + "try { _ = new System.MemoryExtensions.TryWriteInterpolatedStringHandler(1, 1, buffer, out success); } "
            + "catch (System.Exception) { } "
            + "return success; }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Header + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
