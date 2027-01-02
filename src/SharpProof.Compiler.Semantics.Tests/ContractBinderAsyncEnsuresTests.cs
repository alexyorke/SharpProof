using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ContractBinderAsyncEnsuresTests
{
    [Test]
    public void ParamOnlyEnsuresOnAsyncBindsInTotal()
    {
        var (compilation, target) = Create(
            "public static async Task<int> M(int x) { Contract.Requires(x > 0); Contract.Ensures(x > 0); await Task.Yield(); return x; }"
        );
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target) { AwaitsAsync = true };

        var result = new TotalContractBinder(compilation, factory).BindTotal(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.None), result.Failure.ToString());
            Assert.That(
                result.Clauses.Select(static clause => clause.Kind),
                Is.EqualTo(new[] { BoundContractKind.Requires, BoundContractKind.Ensures })
            );
            Assert.That(new ContractBinder(compilation).Bind(target).IsSuccess, Is.True);
        }
    }

    [Test]
    public void ResultTaskEnsuresOnAsyncFailsClosed()
    {
        var (compilation, target) = Create(
            "public static async Task<int> M(int x) { Contract.Ensures(Contract.Result<Task<int>>() != null); return x; }"
        );
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target) { AwaitsAsync = true };

        var result = new TotalContractBinder(compilation, factory).BindTotal(context);

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.InvalidIntrinsicSignature), result.Failure.ToString());
    }

    [Test]
    public void ResultIntEnsuresOnAsyncBindsUnwrapped()
    {
        var (compilation, target) = Create(
            "public static async Task<int> M(int x) { Contract.Ensures(Contract.Result<int>() > 0); await Task.Yield(); return x; }"
        );
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target) { AwaitsAsync = true };

        var result = new TotalContractBinder(compilation, factory).BindTotal(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.None), result.Failure.ToString());
            Assert.That(
                result.Clauses.Select(static clause => clause.Kind),
                Is.EqualTo(new[] { BoundContractKind.Ensures })
            );
            Assert.That(new ContractBinder(compilation).Bind(target).IsSuccess, Is.True);
        }
    }

    [Test]
    public void ParamOnlyEnsuresOnAsyncVoidStaysRejected()
    {
        var (compilation, target) = Create(
            "public static async void M(int x) { Contract.Ensures(x > 0); await Task.Yield(); }"
        );
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target) { AdmitsAsync = true };

        var result = new TotalContractBinder(compilation, factory).BindTotal(context);

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.UnsupportedTarget), result.Failure.ToString());
    }

    private static (CSharpCompilation Compilation, IMethodSymbol Target) Create(string body)
    {
        var source = "using SharpProof.Attributes; using System.Threading.Tasks; "
            + "public static class Subject { " + body + " }";
        var compilation = TestCompilation.Create("AsyncEnsuresContracts", source);
        CompilationAssert.NoErrors(compilation);
        var target = compilation.GetTypeByMetadataName("Subject")!.GetMembers("M").OfType<IMethodSymbol>().Single();
        return ((CSharpCompilation)compilation, target);
    }
}
