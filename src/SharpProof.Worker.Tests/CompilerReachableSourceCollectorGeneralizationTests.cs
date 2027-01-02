using System;
using System.Linq;
using NUnit.Framework;
using SharpProof.CompilerArtifact;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CompilerReachableSourceCollectorGeneralizationTests
{
    [Test]
    public void EmptyStaticConstructorMethodsGetShadowGraphs()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject { static Subject() { } [ZeroAllocations] public static int Root(int x) => Helper(x); static int Helper(int x) => x + 1; }"
        );

        Assert.That(artifact.ReachableSource!.CollectionComplete, Is.True);
        foreach (var fragment in new[] { "Root", "Helper" })
        {
            var body = Body(artifact, fragment);
            Assert.That(body.Graph, Is.Not.Null, fragment);
            Assert.That(body.EffectsCompleteAtEntry, Is.True, fragment);
            Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.None), fragment);
        }
        AssertValidated(artifact);
    }

    [Test]
    public void InstanceMethodTargetGetsAShadowGraph()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject { [ZeroAllocations] public int Root(int x) => x + 1; }"
        );
        var body = Body(artifact, "Root");

        Assert.That(body.Graph, Is.Not.Null);
        Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.None));
        AssertValidated(artifact);
    }

    [Test]
    public void InstanceMethodCallingAStaticHelperGetsACallSkeletonGraph()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject { [ZeroAllocations] public int Root(int x) => Helper(x); static int Helper(int x) => x + 1; }"
        );
        var root = Body(artifact, "Root");

        Assert.That(root.Graph, Is.Not.Null);
        Assert.That(root.IsCallSkeleton, Is.True);
        Assert.That(Summary(artifact, root).UnknownEffects, Is.EqualTo(SourceMayEffect.None));
        Assert.That(Summary(artifact, Body(artifact, "Helper")).UnknownEffects, Is.EqualTo(SourceMayEffect.None));
        AssertValidated(artifact);
    }

    [Test]
    public void GenericMethodLeafTargetStaysUnknown()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public static class Subject { [ZeroAllocations] public static int Root<T>(int x) => x + 1; }"
        );
        var body = Body(artifact, "Root");

        Assert.That(body.Graph, Is.Null);
        Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.All));
        AssertValidated(artifact);
    }

    [Test]
    public void GenericTypeLeafTargetStaysUnknown()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject<T> { [ZeroAllocations] public static int Root(int x) => x + 1; }"
        );
        var body = Body(artifact, "Root");

        Assert.That(body.Graph, Is.Null);
        Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.All));
        AssertValidated(artifact);
    }

    [TestCase("static int Counter; static Subject() { Counter = 1; }")]
    [TestCase("static Subject() { _ = new int[1]; }")]
    public void EffectfulStaticConstructorStaysUnknown(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject { " + initializer
            + " [ZeroAllocations] public static int Root(int x) => Helper(x); static int Helper(int x) => x + 1; }"
        );

        foreach (var fragment in new[] { "Root", "Helper" })
        {
            var body = Body(artifact, fragment);
            Assert.That(body.EffectsCompleteAtEntry, Is.False, fragment);
            Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.All), fragment);
        }
        AssertValidated(artifact);
    }

    [Test]
    public void InstanceChainCallerStaysUnknown()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public class Subject { [ZeroAllocations] public int Root(int x) => Helper(x); int Helper(int x) => x + 1; }"
        );
        var root = Body(artifact, "Root");

        Assert.That(root.Graph, Is.Null);
        Assert.That(Summary(artifact, root).UnknownEffects, Is.EqualTo(SourceMayEffect.All));
        AssertValidated(artifact);
    }

    [Test]
    public void RefParameterHelperStaysUnknown()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public static class Subject { [ZeroAllocations] public static int Root(int x) => Helper(ref x); static int Helper(ref int x) => x + 1; }"
        );

        foreach (var fragment in new[] { "Root", "Helper" })
        {
            var body = Body(artifact, fragment);
            Assert.That(body.Graph, Is.Null, fragment);
            Assert.That(Summary(artifact, body).UnknownEffects, Is.EqualTo(SourceMayEffect.All), fragment);
        }
        AssertValidated(artifact);
    }

    [Test]
    public void GenericCalleeCallerStaysUnknown()
    {
        var artifact = CreateArtifact(
            "using SharpProof.Attributes; public static class Subject { [ZeroAllocations] public static int Root(int x) => Helper<int>(x); static int Helper<T>(int x) => x + 1; }"
        );
        var root = Body(artifact, "Root");

        Assert.That(root.Graph, Is.Null);
        Assert.That(Summary(artifact, root).UnknownEffects, Is.EqualTo(SourceMayEffect.All));
        AssertValidated(artifact);
    }

    private static CompilerManifestArtifact CreateArtifact(string source)
    {
        return CompilerTotalCallableArtifactTests.CreateArtifact(source);
    }

    private static CompilerSourceBodyArtifact Body(CompilerManifestArtifact artifact, string fragment)
    {
        return artifact.ReachableSource!.Bodies.Single(body => body.MethodIdentity.Contains(fragment, StringComparison.Ordinal));
    }

    private static SourceEffectSummary Summary(CompilerManifestArtifact artifact, CompilerSourceBodyArtifact body)
    {
        return EffectSummaryFixpoint.ComputeValidated(
            artifact.ReachableSource!, cancellationToken: TestContext.CurrentContext.CancellationToken
        )[body.BodyId];
    }

    private static void AssertValidated(CompilerManifestArtifact artifact)
    {
        _ = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact, cancellationToken: TestContext.CurrentContext.CancellationToken
        );
    }
}
