using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DestructorBaseFinalizerLoweringTests
{
    [TestCase("class C { ~C() { } }", false)]
    [TestCase("class B { } class C : B { int value; ~C() => value = 1; }", false)]
    [TestCase("class B { static int value; ~B() { value = 1; } } class I : B { } class C : I { ~C() { } }", true)]
    [TestCase("class C : System.IO.MemoryStream { ~C() { } }", true)]
    [TestCase("class B { protected new virtual void Finalize() { } } class C : B { ~C() { } }", true)]
    [TestCase("class C : System.Runtime.InteropServices.SafeHandle { public C() : base(0, true) { } public override bool IsInvalid => true; protected override bool ReleaseHandle() => true; ~C() { } }", true)]
    public async Task DestructorsWithBaseFinalizersLowerWithAnOpaqueBaseCall(string source, bool expectsBaseCall)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "BaseFinalizerLowering",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);

        var declaration = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "C");
        var model = compilation.GetSemanticModel(tree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(declaration, token)!;

        Assert.That(CSharpOperationSemantics.HasBaseFinalizer(method, token), Is.EqualTo(expectsBaseCall));

        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token);
        Assert.That(graph, Is.Not.Null);

        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method) { AdmitsDestructor = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .ToArray();
        if (expectsBaseCall)
        {
            Assert.That(calls, Is.Not.Empty);
            foreach (var call in calls)
            {
                Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            }
        }
        else
        {
            Assert.That(calls, Is.Empty);
        }

        var strict = new TotalLoweringContext(new IrFactory(), method) { AdmitsDestructor = true };
        strict.ModelReceiver();
        var strictLowered = RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false);
        Assert.That(strictLowered.IsExact, Is.EqualTo(!expectsBaseCall));
    }

    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    public async Task BaseFinalizerRunsAfterBodyAndBodyFinallyOnBothNormalAndExceptionalExit(
        bool bodyThrows, bool baseThrows, bool expectsReturned)
    {
        var source = $$"""
            class B { ~B() { } }
            class C : B
            {
                private static int stage;
                ~C()
                {
                    try
                    {
                        stage = 1;
                        {{(bodyThrows ? "throw new System.InvalidOperationException();" : "")}}
                    }
                    finally
                    {
                        stage = 2;
                    }
                }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, path: "FinalizerOrder.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "BaseFinalizerOrder",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);

        var declaration = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "C");
        var model = compilation.GetSemanticModel(tree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(declaration, token)!;
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method) { AdmitsDestructor = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var trace = new List<string>();
        var replay = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(baseThrows))
        {
            CompletedInstructionObserver = (instruction, _, _) =>
            {
                if (instruction is IrWriteInstruction { Region: IrWriteRegion.Static } write)
                {
                    var line = factory.GetOperationInfo(write.Operation).SourceSpan!.Line;
                    trace.Add("write:" + line);
                }
                else if (instruction is IrCallInstruction call &&
                    factory.GetString(factory.GetMemberInfo(call.Member).Name).Contains("base-finalizer", StringComparison.Ordinal))
                {
                    trace.Add("base-finalizer");
                }
            }
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 1000, replay, token);

        var expectedStatus = expectsReturned ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception;
        Assert.That(result.Status, Is.EqualTo(expectedStatus), result.Unsupported?.Detail);
        Assert.That(trace, Is.EqualTo(new[] { "write:9", "write:14", "base-finalizer" }));
    }
}
