using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ExplicitAccessorAdmissionCoverageTests
{
    [TestCase(-1, true)]
    [TestCase(0, false)]
    [TestCase(5, false)]
    [TestCase(6, true)]
    public async Task InlineArrayGetterChecksBoundsBeforeReadingAnOpaqueValue(int index, bool outside)
    {
        var factory = new IrFactory();
        var lowered = await LowerInlineGetterAsync(factory, "int i = " + index + "; return this[i];");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions);

        Assert.That(instructions.OfType<IrHavocInstruction>(), Has.Exactly(1).Items);

        var replay = new IrProgramInterpreter(factory).Execute(lowered.Program);

        Assert.That(replay.Status, Is.EqualTo(outside ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Unsupported));
        Assert.That(replay.ConsumedApproximation, Is.False);
        if (outside)
        {
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        }
    }

    [TestCase("return this[(int)(dynamic)1];")]
    [TestCase("return this[(int)((dynamic)1).Read()];")]
    [TestCase("return this[(int)((dynamic)1).Index];")]
    public async Task InlineArrayGetterRetainsTheDynamicConversionOfItsIndex(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var factory = new IrFactory();
        var lowered = await LowerInlineGetterAsync(factory, body);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => factory.GetString(factory.GetMemberInfo(call.Member).Name)),
            Does.Contain("opaque-call:dynamic-conversion"));
    }

    [TestCase("return this[^1];", "")]
    [TestCase("int i = 0; return this[(int)((dynamic)1).Read(ref i)];", "")]
    [TestCase(
        "return this[0];",
        "namespace System.Runtime.CompilerServices { public sealed class InlineArrayAttribute : System.Attribute { public InlineArrayAttribute(int length) { } } }"
    )]
    public async Task InlineArrayGetterRejectsUnsupportedIndicesAndUntrustedLengths(string body, string declarations)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(declarations);

        var lowered = await LowerInlineGetterAsync(new IrFactory(), body, declarations);

        Assert.That(lowered.IsExact, Is.False);
    }

    private static async Task<FrontendProgramLoweringResult> LowerInlineGetterAsync(
        IrFactory factory,
        string body,
        string declarations = ""
    )
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(declarations);
        var source =
            "[System.Runtime.CompilerServices.InlineArray(6)] public struct Samples { private double first; "
            + "public double Value { get { "
            + body
            + " } } }"
            + declarations;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "InlineArray",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var getter = (await tree.GetRootAsync(token)).DescendantNodes().OfType<AccessorDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(getter, token)!)
        {
            Compilation = compilation,
        };
        var graph = ControlFlowGraph.Create(getter, model, token)!;
        return RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
    }

    [TestCase("get { return 17; }")]
    [TestCase("get => 17;")]
    public async Task ExplicitGetterUsesItsOwnedBodyInsteadOfAutoAccessorAdmission(string getter)
    {
        ArgumentNullException.ThrowIfNull(getter);

        var source = "public sealed class Subject { public static int Value { " + getter + " } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "explicit-accessor.cs");
        var compilation = CSharpCompilation.Create(
            "ExplicitAccessor",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );

        CompilationAssert.NoErrors(compilation);

        using var image = new System.IO.MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);

        var runtime = new System.Runtime.Loader.AssemblyLoadContext("ExplicitAccessor", isCollectible: true);
        try
        {
            image.Position = 0;
            var native = runtime.LoadFromStream(image).GetType("Subject")!.GetProperty("Value")!.GetValue(null);
            Assert.That(native, Is.EqualTo(17));
            var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<AccessorDeclarationSyntax>()
                .Single();
            var model = compilation.GetSemanticModel(tree);
            var target = (IMethodSymbol)model.GetDeclaredSymbol(declaration)!;
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, target);
            var graph = ControlFlowGraph.Create(declaration, model)!;
            Assert.That(context.OwnsBody(graph.OriginalOperation), Is.True);
            Assert.That(RoslynProgramLowering.LowerAutoAccessor(context, declaration), Is.Null);
            var lowered = RoslynProgramLowering.LowerCandidate(graph, context);
            Assert.That(lowered.IsExact, Is.True);
            Assert.That(lowered.ConstructionLimitExceeded, Is.False);
            var replay = new IrProgramInterpreter(factory).Execute(lowered.Program);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)native!)));
        }
        finally
        {
            runtime.Unload();
        }
    }
}
