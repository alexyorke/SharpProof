using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class EffectClaimSplitDeclarationTests
{
    private const string SplitSource = """
        using System;
        using System.IO;
        using SharpProof.Attributes;
        public abstract class Service {
            [SharpProofTrusted("Split declaration test.")]
            [AllowedCapabilities(SharpProofCapability.IO)]
            [AllowedExceptions(typeof(IOException))]
            [EffectContract(SharpProofEffect.Throws, Capabilities = SharpProofCapability.IO | SharpProofCapability.Synchronization, ThrownExceptions = new[] { typeof(IOException), typeof(InvalidOperationException) }, Complete = true)]
            public abstract int Work(int x);
        }
        [ContractFor(typeof(Service))]
        public static class ServiceContracts {
            [AllowedCapabilities(SharpProofCapability.Synchronization)]
            [AllowedExceptions(typeof(InvalidOperationException))]
            public static int Work(Service receiver, int x) => receiver.Work(x);
        }
        """;

    [Test]
    public void SplitTrustedDeclarationsCombineAndProve()
    {
        var declarations = Declare(SplitSource);
        var capabilities = declarations.Where(static d => d.Kind == EffectEvaluationContractKind.AllowedCapabilities).ToImmutableArray();
        var exceptions = declarations.Where(static d => d.Kind == EffectEvaluationContractKind.AllowedExceptions).ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities, Has.Length.EqualTo(1));
            Assert.That(capabilities[0].Outcome, Is.EqualTo(EffectEvaluationOutcome.Proven));
            Assert.That(capabilities[0].Certainty, Is.EqualTo(EffectEvaluationCertainty.TrustedCompleteBoundary));
            Assert.That(exceptions, Has.Length.EqualTo(1));
            Assert.That(exceptions[0].Outcome, Is.EqualTo(EffectEvaluationOutcome.Proven));
            Assert.That(exceptions[0].Certainty, Is.EqualTo(EffectEvaluationCertainty.TrustedCompleteBoundary));
        }
    }

    [Test]
    public void InvalidCompanionCapabilitiesPoisonTheCombinedDeclaration()
    {
        var source = SplitSource.Replace(
            "[AllowedCapabilities(SharpProofCapability.Synchronization)]",
            "[AllowedCapabilities((SharpProofCapability)(1 << 30))]",
            StringComparison.Ordinal);
        var capabilities = Declare(source)
            .Where(static d => d.Kind == EffectEvaluationContractKind.AllowedCapabilities).ToImmutableArray();

        Assert.That(capabilities, Has.Length.EqualTo(1));
        Assert.That(capabilities[0].Outcome, Is.Not.EqualTo(EffectEvaluationOutcome.Proven));
    }

    [Test]
    public void UntrustedSummaryStaysUnprovenWhenSplit()
    {
        var source = SplitSource.Replace("[SharpProofTrusted(\"Split declaration test.\")]", string.Empty, StringComparison.Ordinal);
        var declarations = Declare(source);

        Assert.That(
            declarations.Where(static d => d.Kind is EffectEvaluationContractKind.AllowedCapabilities or EffectEvaluationContractKind.AllowedExceptions)
                .Select(static d => d.Outcome),
            Is.All.Not.EqualTo(EffectEvaluationOutcome.Proven));
    }

    private static System.Collections.Immutable.ImmutableArray<EffectClaimDeclaration> Declare(string source)
    {
        var compilation = TestCompilation.Create("EffectSplit", source);
        CompilationAssert.NoErrors(compilation);
        var method = compilation.GetTypeByMetadataName("Service")!.GetMembers("Work").OfType<IMethodSymbol>().Single();
        var session = new CompilerSemanticSession(compilation, TestContext.CurrentContext.CancellationToken);
        return EffectClaimDeclarations.Declare(method, session, TestContext.CurrentContext.CancellationToken);
    }
}
