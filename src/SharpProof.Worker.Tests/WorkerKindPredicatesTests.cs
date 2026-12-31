using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerKindPredicatesTests
{
    [Test]
    public void BooleanOrIntegerMatchesAnyWidthBooleanAndIntegerKindsOnly()
    {
        foreach (var kind in Enum.GetValues<IrTypeKind>())
        {
            Assert.That(
                WorkerKindPredicates.IsBooleanOrInteger(kind),
                Is.EqualTo(kind is IrTypeKind.Boolean or IrTypeKind.Integer),
                kind.ToString());
        }
    }

    [TestCase("net8.0", true)]
    [TestCase("net8.0-windows", true)]
    [TestCase("net8.0-", true)]
    [TestCase("net8", false)]
    [TestCase("net80", false)]
    [TestCase("net9.0", false)]
    [TestCase("NET8.0", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void Net8TargetFrameworkAdmitsNet8MonikerAndPlatformSuffix(string? targetFramework, bool expected)
    {
        Assert.That(WorkerKindPredicates.IsNet8TargetFramework(targetFramework), Is.EqualTo(expected));
    }

    [TestCase("Assembly", true)]
    [TestCase("assembly", false)]
    [TestCase("Module", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void AssemblyReferenceKindMatchesRoslynKindName(string? kind, bool expected)
    {
        Assert.That(WorkerKindPredicates.IsAssemblyReferenceKind(kind), Is.EqualTo(expected));
    }

    [Test]
    public void AllocatedBytesMetricMatchesOnlyAllocatedBytes()
    {
        foreach (var metric in Enum.GetValues<WorkerResourceMetric>())
        {
            Assert.That(
                WorkerKindPredicates.IsAllocatedBytesMetric(metric),
                Is.EqualTo(metric == WorkerResourceMetric.AllocatedBytes),
                metric.ToString());
        }
        Assert.That(WorkerKindPredicates.IsAllocatedBytesMetric((WorkerResourceMetric)999), Is.False);
    }

    [Test]
    public void DecidedOutcomeMatchesProvenAndRefutedOnly()
    {
        foreach (var outcome in Enum.GetValues<WorkerClaimOutcome>())
        {
            Assert.That(
                WorkerKindPredicates.IsDecidedOutcome(outcome),
                Is.EqualTo(outcome is WorkerClaimOutcome.Proven or WorkerClaimOutcome.Refuted),
                outcome.ToString());
        }
        Assert.That(WorkerKindPredicates.IsDecidedOutcome((WorkerClaimOutcome)999), Is.False);
    }

    [Test]
    public void SingleHashedModuleRequiresExactlyOneModuleWithSha256()
    {
        var hashed = new CompilerReferenceModuleSnapshot { Sha256 = new string('a', 64) };
        var unhashed = new CompilerReferenceModuleSnapshot { Sha256 = "bad" };
        ImmutableArray<CompilerReferenceModuleSnapshot> empty = [];
        ImmutableArray<CompilerReferenceModuleSnapshot> singleHashed = [hashed];
        ImmutableArray<CompilerReferenceModuleSnapshot> singleUnhashed = [unhashed];
        ImmutableArray<CompilerReferenceModuleSnapshot> twoHashed = [hashed, hashed];
        ImmutableArray<CompilerReferenceModuleSnapshot> singleNull = [null!];
        Assert.That(WorkerKindPredicates.HasSingleHashedModule(empty), Is.False);
        Assert.That(WorkerKindPredicates.HasSingleHashedModule(singleHashed), Is.True);
        Assert.That(WorkerKindPredicates.HasSingleHashedModule(singleUnhashed), Is.False);
        Assert.That(WorkerKindPredicates.HasSingleHashedModule(twoHashed), Is.False);
        Assert.That(WorkerKindPredicates.HasSingleHashedModule(singleNull), Is.False);
    }

    [Test]
    public void BackendUnavailableIncludesZ3ExceptionSubclasses()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(WorkerHost.IsBackendUnavailable(new Microsoft.Z3.Z3Exception("backend")), Is.True);
            Assert.That(WorkerHost.IsBackendUnavailable(new DerivedZ3Exception()), Is.True);
            Assert.That(
                WorkerHost.IsBackendUnavailable(new InvalidOperationException("wrap", new DerivedZ3Exception())),
                Is.True);
        }
    }

    [TestCase(false, 0, 1, "parameter:0")]
    [TestCase(true, 0, 1, "this")]
    [TestCase(true, 0, 2, "parameter:0")]
    [TestCase(true, 1, 2, "this")]
    [TestCase(false, 2, 3, "parameter:2")]
    public void VariableDisplayNameUsesReceiverOnlyForTrailingReceiver(bool hasReceiver, int ordinal, int parameterCount, string expected)
    {
        Assert.That(
            CallableClaimResultAssembler.VariableDisplayName(hasReceiver, ordinal, parameterCount),
            Is.EqualTo(expected));
    }

    private sealed class DerivedZ3Exception : Microsoft.Z3.Z3Exception
    {
        internal DerivedZ3Exception()
            : base("backend")
        {
        }
    }
}
