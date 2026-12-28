using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A partial property's accessor runs as an unknown call: its preconditions are
// checked, and nothing is claimed of what it returns or leaves unchanged.
[TestFixture]
public sealed class PartialPropertyTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public sealed partial class Box { public static int Count; public partial int Value { get; set; } } "
        + "public sealed partial class Box { public partial int Value { get { Count++; return 1; } set { Count = value; } } }\n";

    [TestCase("public static int M(Box b) { Contract.Ensures(Contract.Result<int>() == 2); var x = b.Value; return 2; }", "Proven")]
    [TestCase("public static int M(Box b) { Contract.Ensures(Contract.Result<int>() == 1); return b.Value; }", "Unknown")]
    [TestCase(
        "public static int M(Box b) { Contract.Ensures(Contract.Result<int>() == 0); Box.Count = 0; var x = b.Value; return Box.Count; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Ensures(Contract.Result<int>() == 0); Box.Count = 0; b.Value = 5; return Box.Count; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static int M(Box b) { return b == null ? 0 : b.Value; }", "Unknown")]
    [TestCase("[EnforcePure] public static int M(Box b) { return b == null ? 0 : b.Value; }", "Unknown")]
    public async Task ClaimsOverAPartialProperty(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        // Partial properties need C# 13.
        var compilation = TestCompilation.Create(
            "PartialProperty",
            [("Subject.cs", Types + "public static class C { " + member + " }\n")],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        TestCompilation.AssertNoErrors(compilation);
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net9.0",
                WorkerFeatureSet.All,
                new ClaimManifestBuilder(compilation).Build(),
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
