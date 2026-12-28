using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The solver may let a framework initialization run and throw into any handler,
// while replay takes the path this runtime takes. A candidate that needs the
// other path is Unknown, and the run does not fail.
[TestFixture]
internal sealed class CatchReplayTests
{
    private const string Throw = "throw new System.ArgumentNullException(\"a\"); ";

    [TestCase(
        "var n = 0; try { "
            + Throw
            + "} catch (System.InvalidOperationException) { n = 2; } "
            + "catch (System.ArgumentException) { n = 1; } return n;",
        1
    )]
    [TestCase(
        "var n = 0; try { "
            + Throw
            + "} catch (System.ArgumentException) { n = 1; } "
            + "catch (System.InvalidOperationException) { n = 2; } return n;",
        1
    )]
    [TestCase(
        "try { " + Throw + "} catch (System.InvalidOperationException) { return 2; } " + "catch (System.ArgumentException) { return 1; }",
        1
    )]
    [TestCase(
        "var n = 0; try { try { "
            + Throw
            + "} catch (System.ArgumentException) { n = 1; throw; } } "
            + "catch (System.ArgumentNullException) { n += 10; } return n;",
        11
    )]
    [TestCase(
        "var n = 0; try { "
            + Throw
            + "} catch (System.InvalidOperationException) when (n == 0) { n = 2; } "
            + "catch (System.ArgumentException) when (n == 0) { n = 1; } return n;",
        1
    )]
    [TestCase(
        "var n = 0; try { try { "
            + Throw
            + "} finally { n += 1; } } "
            + "catch (System.InvalidOperationException) { n = 5; } catch (System.ArgumentException) { } return n;",
        1
    )]
    [TestCase(
        "var n = 0; try { try { "
            + Throw
            + "} catch (System.InvalidOperationException) { n = 2; } } "
            + "catch (System.ArgumentException) { n = 1; } return n;",
        1
    )]
    // The observed path leaves the method, so replay does not return.
    [TestCase("try { " + Throw + "} catch (System.InvalidOperationException) { return 2; }", 1)]
    // Other initializations replay observes: a scalar fault's message and a warmed collection.
    [TestCase(
        "var n = 0; try { n = System.Math.Abs(int.MinValue); } catch (System.OverflowException) { n = 1; } "
            + "catch (System.InvalidOperationException) { n = 2; } return n;",
        1
    )]
    [TestCase(
        "var n = 0; try { var d = new System.Collections.Generic.Dictionary<int, int>(); d.Add(1, 1); n = d[1]; } "
            + "catch (System.InvalidOperationException) { n = 2; } catch (System.ArgumentException) { n = 3; } return n;",
        1
    )]
    [TestCase(
        "var n = 0; try { n = System.Collections.Generic.Comparer<int>.Default != null ? 1 : 0; } "
            + "catch (System.InvalidOperationException) { n = 2; } return n;",
        1
    )]
    public async Task AViolationOnlyAFailedInitializationReachesIsUnknown(string body, int result)
    {
        var claim = await Verify(body, result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    // A constructor given its message looks nothing up, so nothing else is thrown.
    [Test]
    public async Task HandlersAfterAStoredMessageThrowAreProven()
    {
        var claim = await Verify(
            "var n = 0; try { throw new System.ArgumentException(\"m\"); } "
                + "catch (System.InvalidOperationException) { n = 2; } catch (System.ArgumentException) { n = 1; } return n;",
            1
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // A violation on the observed path is still replayed and refuted.
    [Test]
    public async Task AViolationOnTheObservedPathIsRefuted()
    {
        var claim = await Verify(
            "var n = 0; try { "
                + Throw
                + "} catch (System.InvalidOperationException) { n = 2; } "
                + "catch (System.ArgumentException) { n = 3; } return n;",
            1
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> Verify(string body, int result)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static int Target() { "
            + "Contract.Ensures(Contract.Result<int>() == "
            + result.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "); "
            + body
            + " } }";
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ImmutableArray.Create(Contract.ConditionalSymbol)),
            "/project/Subject.cs"
        );
        var compilation = CSharpCompilation.Create(
            "CatchReplay_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );
        Assert.That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net9.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Errors, Is.Empty);
        }
        return response.ClaimResults.Single();
    }
}
