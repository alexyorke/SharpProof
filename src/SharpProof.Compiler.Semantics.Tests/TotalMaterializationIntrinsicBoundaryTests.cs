using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
internal sealed class TotalMaterializationIntrinsicBoundaryTests
{
    [TestCase("ResultRequires", ContractBindingFailure.ResultOutsideEnsures)]
    [TestCase("ResultWithoutClause", ContractBindingFailure.ResultOutsideEnsures)]
    [TestCase("WrongResultSignature", ContractBindingFailure.InvalidIntrinsicSignature)]
    public void ActualInvalidIntrinsicSourcesKeepPublicAndModuleFailure(string methodName, ContractBindingFailure expected)
    {
        ArgumentNullException.ThrowIfNull(methodName);

        var compilation = Compile();
        var target = Method(compilation, methodName);
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(target, implementationBody: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(resolution.Failure, Is.EqualTo(ContractBindingFailure.None));

        var factory = new IrFactory();
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var intrinsics = new ContractIntrinsicValidator(api);
        var violations = intrinsics.Validate(resolution.Source, resolution.Inventory.ImplementationBody);

        Assert.That(violations, Has.Length.EqualTo(1));
        Assert.That(violations[0].Failure, Is.EqualTo(expected));
        Assert.That(violations[0].Operation.SemanticModel!.Compilation, Is.SameAs(compilation));

        var publicResult = new TotalContractBinder(compilation, factory).BindTotal(new TotalLoweringContext(factory, target));

        Assert.That(publicResult.Failure, Is.EqualTo(expected));
        Assert.That(publicResult.Clauses, Is.Empty);

        var candidates = resolution
            .Inventory.Clauses.Where(static occurrence => occurrence.IsValid)
            .Select(static occurrence => new ContractInvocationCandidate(occurrence.Kind, occurrence.Invocation))
            .ToImmutableArray();
        var moduleResult = TotalContractInvocationMaterialization.Bind(
            new TotalLoweringContext(factory, target),
            api,
            intrinsics,
            resolution,
            candidates,
            requiresOnly: false
        );

        Assert.That(moduleResult.Failure, Is.EqualTo(expected));
        Assert.That(moduleResult.Clauses, Is.Empty);
    }

    [Test]
    public void RequiresOnlyIgnoresActualEnsuresSignatureViolationAndPreservesPredicateTruth()
    {
        var compilation = Compile();
        var target = Method(compilation, "WrongResultSignature");
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(target, implementationBody: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(resolution.Failure, Is.EqualTo(ContractBindingFailure.None));

        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var intrinsics = new ContractIntrinsicValidator(api);
        var violation = intrinsics.Validate(resolution.Source, resolution.Inventory.ImplementationBody).Single();

        Assert.That(violation.EnclosingClauseKind, Is.EqualTo(BoundContractKind.Ensures));
        Assert.That(violation.Failure, Is.EqualTo(ContractBindingFailure.InvalidIntrinsicSignature));

        var candidates = resolution
            .Inventory.Clauses.Where(static occurrence => occurrence.IsValid)
            .Select(static occurrence => new ContractInvocationCandidate(occurrence.Kind, occurrence.Invocation))
            .ToImmutableArray();
        var moduleResult = TotalContractInvocationMaterialization.Bind(
            context,
            api,
            intrinsics,
            resolution,
            candidates,
            requiresOnly: true
        );
        var publicResult = new TotalContractBinder(compilation, factory).BindTotalRequires(context);

        Assert.That(moduleResult.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(publicResult.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(moduleResult.Clauses.Select(clause => clause.Kind), Is.EqualTo(ImmutableArray.Create(BoundContractKind.Requires)));
        Assert.That(publicResult.Clauses.Select(clause => clause.Kind), Is.EqualTo(ImmutableArray.Create(BoundContractKind.Requires)));

        var entry = context.Parameters.Single().Entry;
        var interpreter = new IrInterpreter(factory);
        foreach (var input in ImmutableArray.Create(false, true))
        {
            var values = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                entry,
                factory.CreateBooleanValue(input)
            );
            Assert.That(interpreter.Evaluate(moduleResult.Clauses[0].Value, values).Value!.Boolean, Is.EqualTo(input));
            Assert.That(interpreter.Evaluate(publicResult.Clauses[0].Value, values).Value!.Boolean, Is.EqualTo(input));
            Assert.That(interpreter.Evaluate(moduleResult.Clauses[0].SafeCondition, values).Value!.Boolean, Is.True);
        }
    }

    // The violations are kept with the inventory, and each question still filters them for itself.
    [Test]
    public void KeptViolationsAnswerBothQuestions()
    {
        var compilation = Compile();
        var token = TestContext.CurrentContext.CancellationToken;
        var inventory = EffectiveContractSourceResolver
            .ForCompilation(compilation, token)
            .Resolve(Method(compilation, "WrongResultSignature"), implementationBody: null, cancellationToken: token)
            .Inventory;
        var validator = new ContractIntrinsicValidator(compilation);
        for (var run = 0; run < 2; run++)
        {
            Assert.That(inventory.IntrinsicFailure(validator, requiresOnly: true), Is.EqualTo(ContractBindingFailure.None));
            Assert.That(
                inventory.IntrinsicFailure(validator, requiresOnly: false),
                Is.EqualTo(ContractBindingFailure.InvalidIntrinsicSignature)
            );
        }
    }

    [Test]
    public void ARepeatedDirectWalkNeitherHidesNorImportsNestedViolations()
    {
        var compilation = Compile();
        var target = Method(compilation, "Nested");
        var token = TestContext.CurrentContext.CancellationToken;
        var body = EffectiveContractSourceResolver
            .ForCompilation(compilation, token)
            .Resolve(target, implementationBody: null, cancellationToken: token)
            .Inventory.ImplementationBody;
        var validator = new ContractIntrinsicValidator(compilation);

        Assert.That(validator.Validate(target, body), Is.Empty);

        var nested = validator.Validate(target, body, includeNestedCallables: true);

        Assert.That(
            nested.Select(static violation => violation.Failure),
            Is.EqualTo(new[] { ContractBindingFailure.ResultOutsideEnsures, ContractBindingFailure.OldOutsideEnsures })
        );
        Assert.That(validator.Validate(target, body), Is.Empty);
    }

    private static IMethodSymbol Method(CSharpCompilation compilation, string methodName)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        System.ArgumentNullException.ThrowIfNull(methodName);
        return compilation.GetTypeByMetadataName("IntrinsicSource")!.GetMembers(methodName).OfType<IMethodSymbol>().Single();
    }

    private static CSharpCompilation Compile()
    {
        var compilation = TestCompilation.Create(
            "TotalMaterializationIntrinsicBoundaries",
            """
            using SharpProof.Attributes;
            public static class IntrinsicSource {
                public static bool Nested() {
                    bool Local() { Contract.Requires(Contract.Result<bool>()); return Contract.Old(true); }
                    return Local();
                }
                public static bool ResultWithoutClause() => Contract.Result<bool>();
                public static bool ResultRequires(bool input) { Contract.Requires(Contract.Result<bool>()); return input; }
                public static int WrongResultSignature(bool input) {
                    Contract.Requires(input);
                    Contract.Ensures(Contract.Result<bool>());
                    return 0;
                }
            }
            """
        );
        TestCompilation.AssertNoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        return compilation;
    }
}
