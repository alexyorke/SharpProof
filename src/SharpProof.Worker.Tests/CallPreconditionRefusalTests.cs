using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CallPreconditionRefusalTests
{
    [Test]
    public void ACallClaimWithoutItsProgramIsRejected()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var artifact = Artifact("", token);
        var forged = artifact with
        {
            Callables =
            [
                .. artifact.Callables.Select(static callable =>
                    callable.CallableId.Contains("Caller", StringComparison.Ordinal) ? callable with { Total = null } : callable
                ),
            ],
        };
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(forged, token);

        Assert.Catch<System.Text.Json.JsonException>(
            new Action(() => CompilerManifestArtifactJson.DeserializePrepared(json, out _, cancellationToken: token))
        );
    }

    [Test]
    public void AnExportWithAnAssumptionIsRefused()
    {
        var factory = new Ir.IrFactory();
        var clause = new CompilerTotalClause(
            CompilerContractKind.Assume,
            factory.Boolean(true),
            factory.Boolean(true),
            factory.CreateOperation("assumed"),
            null,
            "assumption"
        );

        Assert.Throws<ArgumentException>(
            new Action(() =>
                CompilerTotalCallableArtifactCodec.EncodeExport(factory, [], [clause], TestContext.CurrentContext.CancellationToken)
            )
        );
    }

    [TestCase("caller-depth", "Contract.Requires(n > 0 && n < 10); ")]
    [TestCase("claim-depth", "")]
    public async Task AnUndecidedCallClaimIsUnknown(string limit, string callerContract)
    {
        ArgumentNullException.ThrowIfNull(limit);
        ArgumentNullException.ThrowIfNull(callerContract);

        var token = TestContext.CurrentContext.CancellationToken;
        var artifact = Artifact(callerContract, token);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(artifact, token),
            out var preparations,
            cancellationToken: token
        );
        var caller = preparations.Single(static preparation =>
            preparation.Total?.CallPreconditions.Any(static row => row.ClaimId != null) == true
            && preparation.Entry.CallableId.Contains("Caller", StringComparison.Ordinal)
        );
        var budgets = new WorkerBudgets { MaximumExpressionDepth = 1 };
        var results = ImmutableArray.CreateBuilder<WorkerClaimResult>();

        await NativeCallPreconditionClaims.VerifyAsync(
            caller,
            CallableEntryFeasibility.Feasible,
            budgets,
            results.Add,
            new MethodResourceBudget(static () => 0, budgets.QueryRlimit, budgets.MethodRlimit),
            token
        );

        Assert.That(
            results.Select(static result => (result.Outcome, result.Reason)),
            Is.Not.Empty.And.All.EqualTo(
                (WorkerClaimOutcome.Unknown, WorkerClaimReason.UnsupportedExpression)
            )
        );
    }

    // Entry feasibility is not a prerequisite for row checks: each row query is a
    // self-contained implication under the caller's requires hypotheses (checked
    // by the solver under the shared resource budget), so an undecided entry no
    // longer short-circuits rows. The contradictory-entry vacuity path is unchanged.
    [Test]
    public async Task AnUnknownEntryStillChecksCallRows()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var artifact = Artifact("", token);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(artifact, token),
            out var preparations,
            cancellationToken: token
        );
        var caller = preparations.Single(static preparation =>
            preparation.Total?.CallPreconditions.Any(static row => row.ClaimId != null) == true
            && preparation.Entry.CallableId.Contains("Caller", StringComparison.Ordinal)
        );
        var entry = new CallableEntryFeasibility(
            CallableEntryFeasibilityKind.Unknown,
            WorkerClaimReason.ResourceLimit,
            [],
            ImmutableHashSet<string>.Empty
        );
        var budgets = new WorkerBudgets();
        var results = ImmutableArray.CreateBuilder<WorkerClaimResult>();

        await NativeCallPreconditionClaims.VerifyAsync(
            caller,
            entry,
            budgets,
            results.Add,
            new MethodResourceBudget(static () => 0, budgets.QueryRlimit, budgets.MethodRlimit),
            token
        );

        Assert.That(
            results.Select(static result => (result.Outcome, result.Reason)),
            Is.Not.Empty.And.All.EqualTo(
                (WorkerClaimOutcome.Refuted, WorkerClaimReason.None)
            )
        );
    }

    [Test]
    public async Task DeepCallerRequiresStillProveShallowCallPrecondition()
    {
        var claim = await SingleCallClaimAsync(Source(Deep("> 70", 70), "n > 0"));

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.None));
    }

    [Test]
    public async Task DeepCallerRequiresNotImplyingCallPreconditionIsRefuted()
    {
        var claim = await SingleCallClaimAsync(Source(Deep("> 0", 70), "n > 0"));

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.None));
    }

    private static string Deep(string tail, int ones)
    {
        return "n" + string.Concat(Enumerable.Repeat(" + 1", ones)) + " " + tail;
    }

    private static string Source(string callerRequires, string takeRequires)
    {
        return "using SharpProof.Attributes;\n"
            + "public static class Subject {\n"
            + "    public static int Take(int n) { Contract.Requires(" + takeRequires + "); return n; }\n"
            + "    public static int Caller(int n) { Contract.Requires(" + callerRequires + "); return Take(n); }\n"
            + "}\n";
    }

    private static async Task<WorkerClaimResult> SingleCallClaimAsync(string source)
    {
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(
            project.Request, project.Bind(), TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(
            static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }

    private static CompilerManifestArtifact Artifact(string callerContract, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(callerContract);
        var compilation = CSharpCompilation.Create(
            "Refusals",
            [
                CSharpSyntaxTree.ParseText(
                    "using SharpProof.Attributes; public static class Subject { "
                        + "public static int Take(int n) { Contract.Requires(n > 0 && n < 100); return n; } "
                        + "public static int Caller(int n) { "
                        + callerContract
                        + "return Take(n); } }",
                    path: "Subject.cs",
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        return CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            token
        );
    }
}
