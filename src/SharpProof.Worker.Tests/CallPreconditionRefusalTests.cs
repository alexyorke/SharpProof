using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A call-precondition claim that cannot be decided is published unknown, with why.
[TestFixture]
public sealed class CallPreconditionRefusalTests
{
    // A call claim cannot be kept without the program it is about, nor an export carry an assumption.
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

    [TestCase("entry", "")]
    [TestCase("caller-depth", "Contract.Requires(n > 0 && n < 10); ")]
    [TestCase("claim-depth", "")]
    public async Task AnUndecidedCallClaimIsUnknown(string limit, string callerContract)
    {
        System.ArgumentNullException.ThrowIfNull(limit);
        System.ArgumentNullException.ThrowIfNull(callerContract);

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
        var entry =
            limit == "entry"
                ? new CallableEntryFeasibility(
                    CallableEntryFeasibilityKind.Unknown,
                    WorkerClaimReason.ResourceLimit,
                    [],
                    ImmutableHashSet<string>.Empty
                )
                : CallableEntryFeasibility.Feasible;
        var budgets = new WorkerBudgets();
        if (limit != "entry")
        {
            budgets.MaximumExpressionDepth = 1;
        }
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
                (WorkerClaimOutcome.Unknown, limit == "entry" ? WorkerClaimReason.ResourceLimit : WorkerClaimReason.UnsupportedExpression)
            )
        );
    }

    private static CompilerManifestArtifact Artifact(string callerContract, CancellationToken token)
    {
        System.ArgumentNullException.ThrowIfNull(callerContract);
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
