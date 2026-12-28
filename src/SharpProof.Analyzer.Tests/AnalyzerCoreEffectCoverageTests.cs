using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AnalyzerCoreEffectCoverageTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void MismatchedOperationBlockCannotEstablishACallableOutcome(bool selected)
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var compilation = AnalyzerTestHost.CreateCompilation(
            "class C { int First() { return 1; } int Second() { return 2; } }", []);
        var tree = compilation.SyntaxTrees.Single();
        var methods = tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        var model = compilation.GetSemanticModel(tree);
        var first = (IMethodSymbol)model.GetDeclaredSymbol(methods[0], cancellation)!;
        var other = model.GetOperation(methods[1].Body!, cancellation)!;
        AnalyzerSemanticOutcome? observed = null;
        var session = new AnalyzerSession(compilation, CompilerConfiguration.AdvisoryAll, cancellation,
            (_, outcome) => observed = outcome);
        // The current driver always pairs a block with its actual owner.
        // Exercise the defensive boundary with a deliberately inconsistent pair.
#pragma warning disable CS0618
        var context = new Microsoft.CodeAnalysis.Diagnostics.OperationBlockAnalysisContext(
            [other], first, compilation, new Microsoft.CodeAnalysis.Diagnostics.AnalyzerOptions([]),
            static _ => throw new AssertionException("Unexpected diagnostic."), static _ => true, cancellation);
#pragma warning restore CS0618
        if (selected)
        { AnalyzerFeaturePipeline.AnalyzeOperationBlock(context, session); }
        else
        { AnalyzerFeaturePipeline.AnalyzeUnselectedOperationBlock(context, session); }
        Assert.That(observed, Is.EqualTo(AnalyzerSemanticOutcome.Abstained));
    }

    [Test]
    public void AMethodWithoutEffectClaimsIsNotApplicable()
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            "public static class Fixture { public static int Target() => 1; }", []);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var method = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration)!;
        var session = new AnalyzerSession(compilation, CompilerConfiguration.AdvisoryAll, TestContext.CurrentContext.CancellationToken);
        var diagnosticsBuilder = ImmutableArray.CreateBuilder<Diagnostic>();
        var outcome = EffectContractDiagnostics.Analyze(method, declaration, session, diagnosticsBuilder.Add, TestContext.CurrentContext.CancellationToken);
        var diagnostics = diagnosticsBuilder.ToImmutable();
        Assert.That(outcome, Is.EqualTo(AnalyzerSemanticOutcome.NotApplicable));
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ReviewedSynchronizationBoundaryStillRequiresSynchronizationPermission()
    {
        var external = AnalyzerTestHost.EmitReference(
            "using SharpProof.Attributes; public static class ExternalFixture { " +
            "[SharpProofTrusted(\"Reviewed synchronization boundary.\")] " +
            "[EffectContract(SharpProofEffect.Synchronizes, PreconditionFree = true, Complete = true)] " +
            "public static extern int Synchronize(); }", "AnalyzerCoreSynchronizationBoundary");
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Fixture { " +
            "[AllowedCapabilities(SharpProofCapability.None)] " +
            "public static int Target() => ExternalFixture.Synchronize(); }",
            "effects", ["SP0016"], new SharpProofAnalyzer(factory), additionalReferences: [external]);
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0016"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Synchronization");
        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
    }

    [Test]
    public async Task DeclaredAllocationDoesNotBecomeAnAdvisoryProof()
    {
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Fixture { " +
            "[EffectContract(SharpProofEffect.Allocates, Complete = true)] " +
            "public static object Target() => new object(); }",
            "effects", ["SP0052"], new SharpProofAnalyzer(factory));
        Assert.That(diagnostics, Is.Empty);
        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
    }

    [TestCase("var value = new object(); return x;", "Allocates", "SharpProofEffect.Throws")]
    [TestCase("lock (gate) { } return x;", "Synchronizes", "SharpProofEffect.Throws | SharpProofEffect.Allocates")]
    [TestCase("return State;", "ReadsReceiverState", "SharpProofEffect.Throws")]
    [TestCase("values[0] = x; return x;", "WritesArgumentState",
        "SharpProofEffect.Throws | SharpProofEffect.Allocates | SharpProofEffect.ReadsReceiverState | SharpProofEffect.ReadsArgumentState | " +
        "SharpProofEffect.ReadsCapturedState | SharpProofEffect.ReadsStaticState | SharpProofEffect.ReadsAmbientState")]
    [TestCase("State = x; return x;", "WritesStaticState", "SharpProofEffect.Throws")]
    [TestCase("throw new System.InvalidOperationException();", "Allocates", "SharpProofEffect.Throws")]
    public async Task EffectContractReportsUndeclaredReachableEffects(string body, string detail, string declaredEffects)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(declaredEffects);
        System.ArgumentNullException.ThrowIfNull(detail);
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public class Fixture { public static int State; " +
            "[EffectContract(" + declaredEffects + ", ThrownExceptions = new[] { typeof(System.Exception) }, Complete = true)] " +
            "public int Target(int x, object gate, int[] values) { " + body + " } }",
            "effects", ["SP0052"], new SharpProofAnalyzer(factory));
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0052"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], detail);
        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
    }

    [TestCase("SharpProofEffect.WritesArgumentState", "WritesArgumentState")]
    [TestCase("SharpProofEffect.ReadsArgumentState", "ReadsArgumentState")]
    [TestCase("SharpProofEffect.Allocates", "Allocates")]
    [TestCase("SharpProofEffect.Throws", "Throws")]
    [TestCase("SharpProofEffect.Synchronizes", "Synchronizes")]
    [TestCase("SharpProofEffect.ReadsAmbientState | SharpProofEffect.WritesAmbientState", "WritesAmbientState")]
    [TestCase("SharpProofEffect.UsesNondeterminism", "UsesNondeterminism")]
    [TestCase("SharpProofEffect.UsesNativeCode", "UsesNativeCode")]
    [TestCase("SharpProofEffect.UsesReflection", "UsesReflection")]
    public async Task ExternalBoundaryEffectsRemainVisibleToCaller(string effects, string detail)
    {
        System.ArgumentNullException.ThrowIfNull(detail);
        System.ArgumentNullException.ThrowIfNull(effects);
        var exceptions = effects == "SharpProofEffect.Throws"
            ? ", ThrownExceptions = new[] { typeof(System.Exception) }" : "";
        var external = AnalyzerTestHost.EmitReference(
            "using SharpProof.Attributes; public static class ExternalFixture { " +
            "[SharpProofTrusted(\"Reviewed boundary.\")] [EffectContract(" + effects + exceptions +
            ", PreconditionFree = true, Complete = true)] " +
            "public static extern int Value(int[] values); }", "AnalyzerCoreEffectBoundary");
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Fixture { " +
            "[EffectContract(SharpProofEffect.None, Complete = true)] " +
            "public static int Target(int[] values) => ExternalFixture.Value(values); }",
            "effects", ["SP0052"], new SharpProofAnalyzer(factory), additionalReferences: [external]);
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0052"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], detail);
        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        var callee = (IMethodSymbol)factory.Session!.Compilation.GetTypeByMetadataName("ExternalFixture")!
            .GetMembers("Value").Single();
        Assert.That(factory.Session.ResolveEffectContract(callee).Kind, Is.EqualTo(EffectContractResolutionKind.Valid));
    }

    [Test]
    public async Task UnspecifiedExternalBoundaryCannotSatisfyEmptyContract()
    {
        var external = AnalyzerTestHost.EmitReference(
            "public static class ExternalFixture { public static extern int Value(); }",
            "AnalyzerCoreUnspecifiedBoundary");
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Fixture { " +
            "[EffectContract(SharpProofEffect.None, Complete = true)] " +
            "public static int Target() => ExternalFixture.Value(); }",
            "effects", ["SP0052"], additionalReferences: [external]);
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0052"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "UsesReflection");
    }
}
