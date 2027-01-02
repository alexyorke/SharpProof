using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class TotalContractInvocationMaterializationRepresentativeTests
{
    private const string SourceText = """
        using SharpProof.Attributes;
        public static class Direct {
            public static bool Run(bool input) {
                Contract.Requires(input);
                Contract.Assume(!input);
                Contract.Ensures(Contract.Result<bool>() == Contract.Old(input));
                return input;
            }
            public static bool Raw() { _ = Ordinary.One(17); return true; }
        }
        public static class Target { public static bool Run(bool input) => input; }
        [ContractFor(typeof(Target))]
        public static class TargetContracts {
            public static bool Run(bool input) {
                Contract.Requires(input);
                Contract.Assume(!input);
                Contract.Ensures(Contract.Result<bool>() == Contract.Old(input));
                return input;
            }
        }
        public static class ByteTarget { public static bool Run(byte value) => value > 0; }
        [ContractFor(typeof(ByteTarget))]
        public static class ByteContracts {
            public static bool Run(byte value) { Contract.Requires(value > 0); return value > 0; }
        }
        public static class IntTarget { public static bool Run(int value) => value > 0; }
        public static class Ordinary { public static int One(int value) => value; }
        """;

    [TestCase(false)]
    [TestCase(true)]
    public void CanonicalPublicBaselineAndModulePreserveStateTruthAndProvenance(bool companion)
    {
        var compilation = Compile();
        var factory = new IrFactory();
        var target = Method(compilation, companion ? "Target" : "Direct", "Run");
        var context = new TotalLoweringContext(factory, target);
        var publicResult = new TotalContractBinder(compilation, factory).BindTotal(context);

        Assert.That(publicResult.Failure, Is.EqualTo(ContractBindingFailure.None));
        AssertTruth(factory, context, publicResult.Clauses);
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(target, implementationBody: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(resolution.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(resolution.UsesCompanion, Is.EqualTo(companion));
        Assert.That(resolution.Inventory.ImplementationBody!.SemanticModel!.Compilation, Is.SameAs(compilation));

        var api = ContractApiSymbols.TryCreate(compilation)!;

        Assert.That(api, Is.Not.Null);

        var candidates = Candidates(resolution);

        Assert.That(candidates.Length, Is.EqualTo(3));
        foreach (var candidate in candidates)
        {
            Assert.That(candidate.Invocation.Arguments.Length, Is.EqualTo(1));
            Assert.That(api.Clauses.GetClauseKind(candidate.Invocation.TargetMethod), Is.EqualTo(candidate.Kind));
        }
        var result = TotalContractInvocationMaterialization.Bind(
            context,
            api,
            new ContractIntrinsicValidator(api),
            resolution,
            candidates,
            requiresOnly: false
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.None));
        AssertTruth(factory, context, result.Clauses);

        Assert.That(
            result.Clauses.Select(clause => clause.Evidence),
            Is.All.EqualTo(companion ? BoundContractEvidence.Companion : BoundContractEvidence.CompilerBoundInvocation)
        );
        Assert.That(
            result.Clauses.Select(clause => clause.SourceSyntax!.Span),
            Is.EqualTo(
                candidates.Select(candidate =>
                    (
                        (candidate.Invocation is null)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(candidate))
                            : (candidate.Invocation.Syntax.Span)
                    )
                )
            )
        );
        Assert.That(
            result.Clauses.Select(clause => clause.DiagnosticText),
            Is.EqualTo(
                candidates.Select(candidate =>
                    (
                        (candidate.Invocation is null)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(candidate))
                            : (candidate.Invocation.Arguments[0].Value.Syntax.ToString())
                    )
                )
            )
        );

        var requires = TotalContractInvocationMaterialization.Bind(
            context,
            api,
            new ContractIntrinsicValidator(api),
            resolution,
            candidates,
            requiresOnly: true
        );

        Assert.That(requires.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(requires.Clauses.Select(clause => clause.Kind), Is.EqualTo(ImmutableArray.Create(BoundContractKind.Requires)));
    }

    [Test]
    public void ActualDifferentWidthCompilerFramesRejectAsModuleArguments()
    {
        var compilation = Compile();
        var factory = new IrFactory();
        var byteTarget = Method(compilation, "ByteTarget", "Run");
        var intTarget = Method(compilation, "IntTarget", "Run");

        Assert.That(byteTarget.Parameters.Single().Type.SpecialType, Is.EqualTo(SpecialType.System_Byte));
        Assert.That(intTarget.Parameters.Single().Type.SpecialType, Is.EqualTo(SpecialType.System_Int32));

        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(byteTarget, implementationBody: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(resolution.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(resolution.UsesCompanion, Is.True);

        var api = ContractApiSymbols.TryCreate(compilation)!;
        var byteContext = new TotalLoweringContext(factory, byteTarget);
        var valid = TotalContractInvocationMaterialization.Bind(
            byteContext,
            api,
            new ContractIntrinsicValidator(api),
            resolution,
            Candidates(resolution),
            requiresOnly: false
        );

        Assert.That(valid.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(valid.Clauses, Has.Length.EqualTo(1));

        var intContext = new TotalLoweringContext(factory, intTarget);

        Assert.That(
            factory.GetVariableInfo(byteContext.Parameters[0].Entry).Type,
            Is.Not.EqualTo(factory.GetVariableInfo(intContext.Parameters[0].Entry).Type)
        );

        var incompatible = TotalContractInvocationMaterialization.Bind(
            intContext,
            api,
            new ContractIntrinsicValidator(api),
            resolution,
            Candidates(resolution),
            requiresOnly: false
        );

        Assert.That(incompatible.Failure, Is.EqualTo(ContractBindingFailure.UnsupportedExpression));
        Assert.That(incompatible.Clauses, Is.Empty);
        Assert.That(new TotalContractBinder(compilation, factory).BindTotal(intContext).IsSuccess, Is.True);
    }

    [Test]
    public void RawIntegerConditionRejectsWithoutEnrollingAnOrdinaryCall()
    {
        var compilation = Compile();
        var factory = new IrFactory();
        var target = Method(compilation, "Direct", "Raw");
        var context = new TotalLoweringContext(factory, target);
        var resolution = EffectiveContractSourceResolver
            .ForCompilation(compilation, TestContext.CurrentContext.CancellationToken)
            .Resolve(target, implementationBody: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(resolution.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(resolution.Inventory.Clauses, Is.Empty);

        var publicResult = new TotalContractBinder(compilation, factory).BindTotal(context);

        Assert.That(publicResult.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(publicResult.Clauses, Is.Empty);

        var invocation = resolution.Inventory.ImplementationBody!.DescendantsAndSelf().OfType<IInvocationOperation>().Single();

        Assert.That(invocation.SemanticModel!.Compilation, Is.SameAs(compilation));
        Assert.That(invocation.Arguments.Length, Is.EqualTo(1));
        Assert.That(invocation.Arguments[0].Value.Type!.SpecialType, Is.EqualTo(SpecialType.System_Int32));

        var api = ContractApiSymbols.TryCreate(compilation)!;

        Assert.That(api.Clauses.GetClauseKind(invocation.TargetMethod), Is.Null);

        var result = TotalContractInvocationMaterialization.Bind(
            context,
            api,
            new ContractIntrinsicValidator(api),
            resolution,
            [new ContractInvocationCandidate(BoundContractKind.Requires, invocation)],
            requiresOnly: false
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.NonBooleanCondition));
        Assert.That(result.Clauses, Is.Empty);
    }

    private static void AssertTruth(IrFactory factory, TotalLoweringContext context, ImmutableArray<BoundTotalContractClause> clauses)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Assert.That(
            clauses.Select(clause => clause.Kind),
            Is.EqualTo(ImmutableArray.Create(BoundContractKind.Requires, BoundContractKind.Assume, BoundContractKind.Ensures))
        );
        var result = context.Result ?? throw new AssertionException("Boolean target must own a result variable.");
        var parameter = context.Parameters.Single();
        var interpreter = new IrInterpreter(factory);
        foreach (var entry in ImmutableArray.Create(false, true))
        {
            foreach (var current in ImmutableArray.Create(false, true))
            {
                foreach (var previous in ImmutableArray.Create(false, true))
                {
                    foreach (var returned in ImmutableArray.Create(false, true))
                    {
                        var values = global::System
                            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                                parameter.Entry,
                                factory.CreateBooleanValue(entry)
                            )
                            .SetItem(parameter.Current, factory.CreateBooleanValue(current))
                            .SetItem(parameter.PreState, factory.CreateBooleanValue(previous))
                            .SetItem(result, factory.CreateBooleanValue(returned));
                        var expected = ImmutableArray.Create(entry, !current, returned == previous);
                        for (var index = 0; index < clauses.Length; index++)
                        {
                            Assert.That(interpreter.Evaluate(clauses[index].Value, values).Value!.Boolean, Is.EqualTo(expected[index]));
                            Assert.That(interpreter.Evaluate(clauses[index].SafeCondition, values).Value!.Boolean, Is.True);
                        }
                    }
                }
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BindTotalRejectsForeignImplementationBodyLikeContractBinder(bool requiresOnly)
    {
        var compilation = Compile();
        var target = Method(compilation, "Direct", "Run");
        var otherMethod = Method(compilation, "Direct", "Raw");
        var tree = target.DeclaringSyntaxReferences[0].SyntaxTree;
        var model = compilation.GetSemanticModel(tree);
        var foreignBody = model.GetOperation(otherMethod.DeclaringSyntaxReferences[0].GetSyntax());
        var matchingBody = model.GetOperation(target.DeclaringSyntaxReferences[0].GetSyntax());

        var classifier = new ContractBinder(compilation);
        var factory = new IrFactory();
        var totalBinder = new TotalContractBinder(classifier, factory);
        var context = new TotalLoweringContext(factory, target);

        var classifierRejected = requiresOnly
            ? classifier.BindRequires(target, foreignBody)
            : classifier.Bind(target, foreignBody);
        var totalRejected = requiresOnly
            ? totalBinder.BindTotalRequires(context, foreignBody)
            : totalBinder.BindTotal(context, foreignBody);

        Assert.That(classifierRejected.Failure, Is.EqualTo(ContractBindingFailure.UnsupportedTarget));
        Assert.That(totalRejected.Failure, Is.EqualTo(ContractBindingFailure.UnsupportedTarget));
        Assert.That(totalRejected.IsSuccess, Is.False);
        Assert.That(totalRejected.Clauses, Is.Empty);

        var totalAccepted = requiresOnly
            ? totalBinder.BindTotalRequires(context, matchingBody)
            : totalBinder.BindTotal(context, matchingBody);
        Assert.That(totalAccepted.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(totalAccepted.IsSuccess, Is.True);
        Assert.That(totalAccepted.Clauses, Has.Length.EqualTo(requiresOnly ? 1 : 3));
    }

    private static ImmutableArray<ContractInvocationCandidate> Candidates(EffectiveContractSourceResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        return
        [
            .. resolution
                .Inventory.Clauses.Where(static occurrence => occurrence.IsValid)
                .Select(static occurrence => new ContractInvocationCandidate(occurrence.Kind, occurrence.Invocation)),
        ];
    }

    private static IMethodSymbol Method(CSharpCompilation compilation, string typeName, string methodName)
    {
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(compilation);
        var method = compilation.GetTypeByMetadataName(typeName)!.GetMembers(methodName).OfType<IMethodSymbol>().Single();
        Assert.That(SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly), Is.True);
        return method;
    }

    private static CSharpCompilation Compile()
    {
        var compilation = TestCompilation.Create("TotalRawMaterializationRepresentatives", SourceText);
        CompilationAssert.NoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        CompilationAssert.EmitSucceeded(emitted);
        return compilation;
    }
}
