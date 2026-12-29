using System.Text.Json;
using NUnit.Framework;
using SharpProof.CompilerArtifact;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ReachableGraphRejectionBoundaryTests
{
    [TestCase("types")]
    [TestCase("roots")]
    [TestCase("term")]
    [TestCase("valid")]
    public void CheckedArtifactApisKeepReachableGraphRejectionBoundary(string mutation)
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; static class Subject { [ZeroAllocations] public static int Target(int value) => value + 1; }"
        );
        var graph = artifact.ReachableSource!.Bodies.Single().Graph!;

        Assert.That(graph, Is.Not.Null);
        switch (mutation)
        {
            case "types":
                graph = graph with { Types = default };
                break;
            case "roots":
                graph = graph with { Roots = [int.MaxValue] };
                break;
            case "term":
                graph = graph with { Terms = [null!] };
                break;
            case "valid":
                CompilerManifestArtifactJson.Validate(artifact, cancellationToken: TestContext.CurrentContext.CancellationToken);
                var payload = CompilerManifestArtifactJson.Serialize(
                    artifact,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                );
                Assert.That(
                    CompilerManifestArtifactJson
                        .Deserialize(payload, cancellationToken: TestContext.CurrentContext.CancellationToken)
                        .ReachableSource!.Bodies,
                    Has.Length.EqualTo(1)
                );
                return;
        }
        {
            artifact = artifact with
            {
                ReachableSource = artifact.ReachableSource! with
                {
                    Bodies = artifact.ReachableSource!.Bodies.ReplaceReference(
                        artifact.ReachableSource!.Bodies.Single(),
                        artifact.ReachableSource!.Bodies.Single() with
                        {
                            Graph = graph,
                        }
                    ),
                },
            };
        }
        var malformed = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.Deserialize(malformed, cancellationToken: TestContext.CurrentContext.CancellationToken)
            )
        );
        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.Validate(artifact, cancellationToken: TestContext.CurrentContext.CancellationToken)
            )
        );
        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.Serialize(artifact, cancellationToken: TestContext.CurrentContext.CancellationToken)
            )
        );
    }
}
