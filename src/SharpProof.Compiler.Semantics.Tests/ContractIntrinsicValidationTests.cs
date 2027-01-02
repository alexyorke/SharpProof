using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Testing;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ContractIntrinsicValidationTests
{
    [Test]
    public void ResultInsideOldMapsToNestedFailureForDirectContract()
    {
        Assert.That(
            Bind(ContractIntrinsicValidationFixtures.DirectContract, "Target", "Read").Failure,
            Is.EqualTo(ContractBindingFailure.NestedOld)
        );
    }

    [TestCase("async System.Threading.Tasks.Task<int>", "int")]
    [TestCase("async System.Threading.Tasks.ValueTask<int>", "int")]
    public void AsyncResultMatchesTheUnwrappedReturnType(string returnType, string resultType)
    {
        var source = "using SharpProof.Attributes; public static class Target { public static " + returnType
            + " Read(int x) { Contract.Ensures(Contract.Result<" + resultType + ">() >= 0); await System.Threading.Tasks.Task.Yield(); return x; } }";

        Assert.That(
            Bind(source, "Target", "Read").Failure,
            Is.EqualTo(ContractBindingFailure.None)
        );
    }

    [TestCase("async System.Threading.Tasks.Task<int>", "string")]
    [TestCase("async System.Threading.Tasks.Task", "object")]
    [TestCase("", "int")]
    public void MismatchedResultTypesStayInvalid(string returnType, string resultType)
    {
        var signature = returnType.Length == 0 ? "void" : returnType;
        var tail = returnType.EndsWith("Task<int>", StringComparison.Ordinal) ? "return x;" : "return;";
        var source = "using SharpProof.Attributes; public static class Target { public static " + signature
            + " Read(int x) { Contract.Ensures(Contract.Result<" + resultType + ">() != null); " + tail + " } }";

        Assert.That(
            Bind(source, "Target", "Read").Failure,
            Is.EqualTo(ContractBindingFailure.InvalidIntrinsicSignature)
        );
    }

    [Test]
    public void ResultInsideOldMapsToNestedFailureForCompanionContract()
    {
        Assert.That(
            Bind(ContractIntrinsicValidationFixtures.CompanionContract, "Target", "Read").Failure,
            Is.EqualTo(ContractBindingFailure.NestedOld)
        );
    }

    [Test]
    public void IndirectIntrinsicCallsFailClosed()
    {
        Assert.That(
            Bind(ContractIntrinsicValidationFixtures.IndirectIntrinsicCalls, "Target", "Read").Failure,
            Is.EqualTo(ContractBindingFailure.ResultOutsideEnsures)
        );
    }

    private static ContractBindingResult Bind(string source, string typeName, string methodName)
    {
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);
        var compilation = TestCompilation.Create("ContractIntrinsicValidation", source);

        var method = compilation.GetTypeByMetadataName(typeName)!.GetMembers(methodName).OfType<IMethodSymbol>().Single();
        return new ContractBinder(compilation).Bind(method);
    }
}
