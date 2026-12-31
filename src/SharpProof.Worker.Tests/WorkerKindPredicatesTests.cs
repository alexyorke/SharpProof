using NUnit.Framework;
using SharpProof.Ir;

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
