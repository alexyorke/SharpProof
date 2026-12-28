using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `lock` on a System.Threading.Lock is `using (gate.EnterScope())`: both calls are unknown, either may throw, and
// what the block wrote stays written when it throws. A counterexample past an unknown call cannot be replayed.
[TestFixture]
public sealed class LockTypeStatementTests
{
    private const string Types =
        "#nullable enable\nusing System;\nusing System.Threading;\nusing SharpProof.Attributes;\n"
        + "public static class S { public static int V; } ";

    [TestCase("public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 1); lock (g) { return 1; } }", "Proven")]
    [TestCase("public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 2); lock (g) { return 1; } }", "Unknown")]
    [TestCase(
        "public static int M(Lock? g) { Contract.Ensures(Contract.Result<int>() == 1); if (g != null) return 1; lock (g!) { } return 2; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 0); S.V = 0; lock (g) { return S.V; } }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 1); lock (g) { S.V = 1; } return S.V; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 1); var x = 0; try { lock (g) { x = 1; } } catch (Exception) { } return x; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 0); var x = 0; try { lock (g) { x = 1; throw new InvalidOperationException(); } } catch (Exception) { } return x; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Lock g) { Contract.Ensures(Contract.Result<int>() == 3); lock (g) { static int F() => 2; return F(); } }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(Lock g, int n) { Contract.Ensures(Contract.Result<int>() == 0); return H(g, n); } static int H(Lock g, int n) { lock (g) { if (n > 0) return n; return 0; } }",
        "Unknown"
    )]
    public async Task ClaimsOverALockOnALock(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [
                CSharpSyntaxTree.ParseText(
                    Types + "public static class C { " + member + " }\n",
                    new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: [Contract.ConditionalSymbol]),
                    "Subject.cs",
                    System.Text.Encoding.UTF8,
                    TestContext.CurrentContext.CancellationToken
                ),
            ],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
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
