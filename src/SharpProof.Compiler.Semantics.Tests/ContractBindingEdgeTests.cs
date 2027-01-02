using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Testing;

namespace SharpProof.Compiler.Semantics.Test;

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

    [Test]
    public void AClauseThatDeclaresALocalBinds()
    {
        var result = Bind(
            "using SharpProof.Attributes; public static class C { public static void M(object value) { "
                + "Contract.Requires(value is int number && number > 0); } }"
        );

        Assert.That(result.IsSuccess, Is.True, result.Failure.ToString());
    }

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

    [TestCase(
        "using SharpProof.Attributes; public sealed class C([Positive] int x) { public int X => x; } public static class Caller { public static C Make() => new C(1); }",
        true,
        1
    )]
    [TestCase(
        "public sealed class TagAttribute : System.Attribute { } public sealed record C([Tag] int X); public static class Caller { public static C Make() => new C(1); }",
        true,
        0
    )]
    [TestCase(
        "using SharpProof.Attributes; public sealed record C([InRange(1, 4)] int X); public static class Caller { public static C Make() => new C(2); }",
        true,
        1
    )]
    [TestCase(
        "using SharpProof.Attributes; public sealed class C([Positive] string x) { public string X => x; } public static class Caller { public static C Make() => new C(\"a\"); }",
        false,
        0
    )]
    public async Task PrimaryConstructorsBindValidParameterContracts(string source, bool exact, int obligations)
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
        Assert.That(lowered.CallPreconditions, Has.Count.EqualTo(obligations));
        Assert.That(lowered.Program.Blocks, Is.Not.Empty);
    }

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

    [Test]
    public void TotalBodyLoweringMutatesElementsTreatsAllHeapWritesCallsAndMemoryHavocsAsMutating()
    {
        var factory = new IrFactory();
        var intSeqType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var intVar = factory.CreateVariable("x", factory.IntegerType);
        var objVar = factory.CreateVariable("o", factory.ObjectType);
        var seqVar = factory.CreateVariable("s", intSeqType);
        var op = factory.CreateOperation("test", new IrSourceSpan("test.cs", 0, 1, 1, 1));

        foreach (var region in new[]
                 {
                     IrWriteRegion.Parameter,
                     IrWriteRegion.Field,
                     IrWriteRegion.Static,
                     IrWriteRegion.Element,
                     IrWriteRegion.Unknown
                 })
        {
            var writeBuilder = new IrProgramBuilder(factory);
            var writeEntry = writeBuilder.CreateBlock("entry");
            writeBuilder.SetEntry(writeEntry);
            writeBuilder.Write(writeEntry, op, region);
            writeBuilder.Return(writeEntry, op);
            Assert.That(TotalBodyLowering.MutatesElements(writeBuilder.Build()), Is.True, region.ToString());
        }

        var localWriteBuilder = new IrProgramBuilder(factory);
        var localWriteEntry = localWriteBuilder.CreateBlock("entry");
        localWriteBuilder.SetEntry(localWriteEntry);
        localWriteBuilder.Write(localWriteEntry, op, IrWriteRegion.Local);
        localWriteBuilder.Return(localWriteEntry, op);
        Assert.That(TotalBodyLowering.MutatesElements(localWriteBuilder.Build()), Is.False, "Local");

        var storeBuilder = new IrProgramBuilder(factory);
        var storeEntry = storeBuilder.CreateBlock("entry");
        storeBuilder.SetEntry(storeEntry);
        storeBuilder.Store(storeEntry, op, new IrSequenceLocation(factory.IntegerType, factory.Variable(seqVar), factory.Integer(0)), factory.Integer(1));
        storeBuilder.Return(storeEntry, op);
        Assert.That(TotalBodyLowering.MutatesElements(storeBuilder.Build()), Is.True, "Store");

        foreach (var kind in new[] { IrHavocKind.Memory, IrHavocKind.VariablesAndMemory })
        {
            var havocBuilder = new IrProgramBuilder(factory);
            var havocEntry = havocBuilder.CreateBlock("entry");
            havocBuilder.SetEntry(havocEntry);
            if (kind == IrHavocKind.Memory)
            {
                havocBuilder.Havoc(havocEntry, op, kind);
            }
            else
            {
                havocBuilder.Havoc(havocEntry, op, kind, intVar);
            }
            havocBuilder.Return(havocEntry, op);
            Assert.That(TotalBodyLowering.MutatesElements(havocBuilder.Build()), Is.True, kind.ToString());
        }

        var varHavocBuilder = new IrProgramBuilder(factory);
        var varHavocEntry = varHavocBuilder.CreateBlock("entry");
        varHavocBuilder.SetEntry(varHavocEntry);
        varHavocBuilder.Havoc(varHavocEntry, op, IrHavocKind.Variables, intVar);
        varHavocBuilder.Return(varHavocEntry, op);
        Assert.That(TotalBodyLowering.MutatesElements(varHavocBuilder.Build()), Is.False, "VariablesHavoc");

        var instanceMember = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "Mutate", factory.IntegerType, isStatic: false);
        var receiverCallBuilder = new IrProgramBuilder(factory);
        var receiverCallEntry = receiverCallBuilder.CreateBlock("entry");
        receiverCallBuilder.SetEntry(receiverCallEntry);
        receiverCallBuilder.Call(receiverCallEntry, op, target: intVar, instanceMember, receiver: factory.Variable(objVar));
        receiverCallBuilder.Return(receiverCallEntry, op);
        Assert.That(TotalBodyLowering.MutatesElements(receiverCallBuilder.Build()), Is.True, "CallWithReceiverAndTarget");
    }

    private static ContractBindingResult Bind(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("ContractEdge", source);
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();
        return new ContractBinder(compilation).Bind(method);
    }
}
