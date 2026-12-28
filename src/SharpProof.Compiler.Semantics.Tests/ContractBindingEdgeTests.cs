using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Testing;

namespace SharpProof.Compiler.Semantics.Test;

// Contract shapes at the edge of what binding accepts.
[TestFixture]
public sealed class ContractBindingEdgeTests
{
    [Test]
    public async Task PoolingValueTaskBuildersRequireAsyncRootAdmission()
    {
        var compilation = TestCompilation.Create(
            "PoolingRoot",
            """
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            public static class C
            {
                [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                public static async ValueTask M() { }
            }
            """
        );
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var method = compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration)!;

        Assert.That(CallableSubset.IsSupported(method, declaration, allowAsync: true), Is.True);
        Assert.That(CallableSubset.IsSupported(method, declaration), Is.False);
    }

    [Test]
    public void EachIntrinsicHasItsOwnInvalidSignature()
    {
        var classifications = new[]
        {
            ContractIntrinsicViolationClassification.InvalidSignature(ContractIntrinsic.Result),
            ContractIntrinsicViolationClassification.InvalidSignature(ContractIntrinsic.Old),
            ContractIntrinsicViolationClassification.InvalidSignature(ContractIntrinsic.ValueAtReturn),
        };

        Assert.That(classifications.Distinct().Count(), Is.EqualTo(3));
    }

    // A clause may name a local its own condition declares.
    [Test]
    public void AClauseThatDeclaresALocalBinds()
    {
        var result = Bind(
            "using SharpProof.Attributes; public static class C { public static void M(object value) { "
                + "Contract.Requires(value is int number && number > 0); } }"
        );

        Assert.That(result.IsSuccess, Is.True, result.Failure.ToString());
    }

    // An attribute of the contract's name that this compilation declares itself is not the trusted one.
    [Test]
    public void ALookalikeClosedAttributeIsRejected()
    {
        var result = Bind(
            "namespace SharpProof.Attributes { [System.AttributeUsage(System.AttributeTargets.Parameter)] "
                + "public sealed class PositiveAttribute : System.Attribute { } } "
                + "public static class C { public static void M([SharpProof.Attributes.Positive] int value) { } }"
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
    }

    [Test]
    public void ASourceAttributeConditionPastTheDisplayLimitIsNotQuoted()
    {
        var compilation = TestCompilation.Create(
            "DisplayLimit",
            "using SharpProof.Attributes; public static class C { public static void M([Positive] int value) { } }"
        );
        var parameter = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single().Parameters.Single();
        var attribute = parameter.GetAttributes().Single();
        var validation = ClosedContractAttributeValidator.Validate(
            attribute,
            parameter.Type,
            parameter.RefKind,
            ContractApiSymbols.TryCreate(compilation)!.Selections,
            includeUnsigned64: true
        );

        var text = ClosedContractAttributeBinding.FormatDiagnosticText(
            attribute,
            validation,
            new string('n', ClosedContractAttributeBinding.MaximumDiagnosticConditionLength)
        );

        Assert.That(text, Is.EqualTo("[condition exceeds the display limit]"));
    }

    // A primary constructor with a contract attribute has no body that checks it, so it is not called.
    // Ordinary non-contract attributes (such as serialization metadata) do not prevent calling it.
    [TestCase(
        "using SharpProof.Attributes; public sealed class C([Positive] int x) { public int X => x; } public static class Caller { public static C Make() => new C(1); }",
        false
    )]
    [TestCase(
        "public sealed class TagAttribute : System.Attribute { } public sealed record C([Tag] int X); public static class Caller { public static C Make() => new C(1); }",
        true
    )]
    public async Task APrimaryConstructorRejectsOnlyContractAttributes(string source, bool exact)
    {
        ArgumentNullException.ThrowIfNull(source);

        var compilation = TestCompilation.Create("PrimaryAttributes", source);
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(
            syntax,
            model,
            TestContext.CurrentContext.CancellationToken
        )!;
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);

        var lowered = TotalBodyLowering.Lower(compilation, graph, context, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks, Is.Not.Empty);
    }

    // The size of a callee's body is remembered, so every call of it gets the first call's answer:
    // a body past the work limit is not expanded, and a small one is.
    [TestCase(1, true)]
    [TestCase(TotalBodyLowering.MaximumWork, false)]
    public async Task EveryCallOfACalleeSharesTheAnswerAboutItsSize(int statements, bool exact)
    {
        var compilation = TestCompilation.Create(
            "CalleeSize",
            "public static class C { static int Callee(int x) { "
                + string.Concat(Enumerable.Repeat("x = 1; ", statements))
                + "return x; } "
                + "public static int Caller(int x) => Callee(x) + Callee(x); }"
        );
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Last();
        var model = compilation.GetSemanticModel(tree);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(
            syntax,
            model,
            TestContext.CurrentContext.CancellationToken
        )!;

        for (var run = 0; run < 2; run++)
        {
            var lowered = TotalBodyLowering.Lower(
                compilation,
                graph,
                new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!),
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(lowered.IsExact, Is.EqualTo(exact));
        }
    }

    // A nested companion of an open generic type is specialized layer by layer, outer types first.
    [Test]
    public async Task ACompanionNestedInANonGenericTypeBinds()
    {
        var compilation = TestCompilation.Create(
            "NestedCompanion",
            "using SharpProof.Attributes; public sealed class Box<T> { public int Read(bool condition) => 0; } "
                + "public static class Contracts { [ContractFor(typeof(Box<>))] public static class BoxContracts<T> { "
                + "public static int Read(Box<T> receiver, bool condition) { Contract.Requires(condition); return 0; } } } "
                + "public static class Caller { public static int Call(Box<int> box, bool flag) => box.Read(flag); }"
        );
        var tree = compilation.SyntaxTrees.Single();
        var invocation = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Last();
        var target = (IMethodSymbol)compilation.GetSemanticModel(tree).GetSymbolInfo(invocation).Symbol!;

        var result = new ContractBinder(compilation).Bind(target);

        Assert.That(result.IsSuccess, Is.True, result.Failure.ToString());
    }

    // Without the contract API no companion can apply, and a callee without source has none written for it.
    [TestCase(false)]
    [TestCase(true)]
    public void ACalleeTheBinderCannotReadIsNotBound(bool source)
    {
        var compilation = TestCompilation.Create(
            "Unbindable",
            "public static class C { public static void M() { } }",
            includeSharpProofReference: false
        );
        var factory = new IrFactory();
        var binder = new TotalContractBinder(compilation, factory);
        var metadata = compilation.GetSpecialType(SpecialType.System_Object).GetMembers("ReferenceEquals").OfType<IMethodSymbol>().Single();

        var result = source
            ? binder.BindTotalSourceRequires(new TotalLoweringContext(factory, metadata), TestContext.CurrentContext.CancellationToken)
            : binder.BindTotalCompanionRequires(new TotalLoweringContext(factory, metadata), TestContext.CurrentContext.CancellationToken);

        Assert.That(
            result.Failure,
            Is.EqualTo(source ? ContractBindingFailure.UnsupportedTarget : ContractBindingFailure.ContractApiUnavailable)
        );
    }

    [Test]
    public void TotalBodyLoweringElementHelpersClassifyWritesAndTermShapes()
    {
        var factory = new IrFactory();
        var intSeqType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var objSeqType = factory.GetOrCreateSequenceType(factory.ObjectType);
        var intVar = factory.CreateVariable("x", factory.IntegerType);
        var flagVar = factory.CreateVariable("flag", factory.BooleanType);
        var intSeqVar = factory.CreateVariable("ints", intSeqType);
        var objSeqVar = factory.CreateVariable("objs", objSeqType);
        var op = factory.CreateOperation("test", new IrSourceSpan("test.cs", 0, 1, 1, 1));
        var member = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "Opaque", factory.IntegerType, isStatic: true);

        // MutatesElements + BodyTerms on pure, opaque-call, and write programs.
        var pureBuilder = new IrProgramBuilder(factory);
        var pureEntry = pureBuilder.CreateBlock("entry");
        pureBuilder.SetEntry(pureEntry);
        pureBuilder.Assign(pureEntry, op, intVar, factory.Integer(1));
        pureBuilder.Return(pureEntry, op, factory.Variable(intVar));
        var pureProgram = pureBuilder.Build();

        Assert.That(TotalBodyLowering.MutatesElements(pureProgram), Is.False);
        Assert.That(TotalBodyLowering.BodyTerms(pureProgram).ToArray(), Is.Not.Empty);

        var callBuilder = new IrProgramBuilder(factory);
        var callEntry = callBuilder.CreateBlock("entry");
        callBuilder.SetEntry(callEntry);
        callBuilder.Call(callEntry, op, target: null, member, receiver: null);
        callBuilder.Return(callEntry, op);

        Assert.That(TotalBodyLowering.MutatesElements(callBuilder.Build()), Is.True);

        foreach (var region in new[] { IrWriteRegion.Element, IrWriteRegion.Field, IrWriteRegion.Parameter })
        {
            var writeBuilder = new IrProgramBuilder(factory);
            var writeEntry = writeBuilder.CreateBlock("entry");
            writeBuilder.SetEntry(writeEntry);
            writeBuilder.Write(writeEntry, op, region);
            writeBuilder.Return(writeEntry, op);
            Assert.That(TotalBodyLowering.MutatesElements(writeBuilder.Build()), Is.True, region.ToString());
        }

        // ReadsElements across every composite and leaf term kind.
        var intRead = factory.SequenceAccess(factory.Variable(intSeqVar), factory.Integer(0));
        var objRead = factory.SequenceAccess(factory.Variable(objSeqVar), factory.Integer(0));
        var opaque = factory.PureOpaque(member, receiver: null);
        var pureInt = factory.Variable(intVar);
        var pureFlag = factory.Variable(flagVar);
        var pureSeq = factory.Variable(intSeqVar);

        Assert.That(TotalBodyLowering.ReadsElements(factory, [intRead]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [opaque]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.Unary(IrUnaryOperator.Negate, intRead)]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.Binary(IrBinaryOperator.Add, pureInt, intRead)]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.Conditional(pureFlag, pureInt, intRead)]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.Cast(factory.IntegerType, objRead)]), Is.True);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.Length(pureSeq)]), Is.False);
        Assert.That(TotalBodyLowering.ReadsElements(factory, [factory.TypeTest(objRead, factory.ObjectType, exact: false)]), Is.True);
        Assert.That(
            TotalBodyLowering.ReadsElements(
                factory,
                [
                    factory.Unary(IrUnaryOperator.Negate, pureInt),
                    factory.Binary(IrBinaryOperator.Add, pureInt, factory.Integer(1)),
                    factory.Conditional(pureFlag, pureInt, factory.Integer(0)),
                    factory.Cast(factory.ObjectType, pureSeq),
                    factory.TypeTest(pureSeq, factory.ObjectType, exact: false),
                ]
            ),
            Is.False
        );
    }

    private static ContractBindingResult Bind(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("ContractEdge", source);
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();
        return new ContractBinder(compilation).Bind(method);
    }
}
