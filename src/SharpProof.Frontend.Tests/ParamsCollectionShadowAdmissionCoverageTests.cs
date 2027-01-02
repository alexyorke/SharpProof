using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ParamsCollectionShadowAdmissionCoverageTests
{
    [TestCase("s.Split('/', '\\\\')", 2, ArgumentKind.ParamCollection)]
    [TestCase("s.Split()", 0, ArgumentKind.ParamCollection)]
    [TestCase("s.Split('-', ':', '.')", 3, ArgumentKind.ParamCollection)]
    [TestCase("s.Split(a, b)", 2, ArgumentKind.ParamCollection)]
    [TestCase("s.Split(a, a = b)", 2, ArgumentKind.ParamCollection)]
    [TestCase("s.Split([a, b])", 2, ArgumentKind.Explicit)]
    [TestCase("s.Split([])", 0, ArgumentKind.Explicit)]
    [TestCase("s.Split(separator: [a, b])", 2, ArgumentKind.Explicit)]
    [TestCase("s.Split((System.ReadOnlySpan<char>)[a, b])", 2, ArgumentKind.Explicit)]
    public async Task StringSplitWithExpandedSeparatorsLowersAgainstNet10(string expression, int count, ArgumentKind expectedKind)
    {
        var (invocation, compilation, lowered, factory) = await LowerSplitAsync(expression);

        Assert.That(invocation.Arguments.Single().ArgumentKind, Is.EqualTo(expectedKind));
        Assert.That(CSharpOperationSemantics.ExpandedStringSeparators(invocation, compilation)?.Elements.Length, Is.EqualTo(count));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);

        var call = instructions.OfType<IrCallInstruction>().Single();

        Assert.That(call.Arguments.Length, Is.EqualTo(count));
        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            lowered
                .Program.Blocks.Select(block => block.Terminator)
                .OfType<IrThrowInstruction>()
                .Any(thrown => thrown.ExceptionKind == IrExceptionKind.NullReference),
            Is.True
        );
    }

    [TestCase("((string)((dynamic)s).GetText()).Split(a, b)", true)]
    [TestCase("s.Split(a, (char)((dynamic)s).GetSeparator())", true)]
    [TestCase("((string)((dynamic)s).GetText(ref s)).Split(a, b)", true)]
    [TestCase("s.Split(a, (char)((dynamic)s).GetSeparator(ref s))", true)]
    public async Task StringSplitRequiresLowerableReceiverAndSeparators(string expression, bool exact)
    {
        var (invocation, compilation, lowered, _) = await LowerSplitAsync(expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringSeparators(invocation, compilation), Is.Not.Null);
        Assert.That(lowered.IsExact, Is.EqualTo(exact));
    }

    [TestCase("s.Split(new System.ReadOnlySpan<char>(new[] { a, b }))")]
    [TestCase("s.Split(new[] { a, b })")]
    [TestCase("s.Split((char[])[a, b])")]
    [TestCase("s.Split((System.ReadOnlySpan<char>)(char[])[a, b])")]
    [TestCase("s.Split([.. new[] { a }, b])")]
    [TestCase("s.Split(a)")]
    public async Task StringSplitKeepsOtherOverloadsOutsideTheExpandedSpanRule(string expression)
    {
        var (invocation, compilation, _, _) = await LowerSplitAsync(expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringSeparators(invocation, compilation), Is.Null);
    }

    [TestCase("string.GetHashCode([a, b])", 2)]
    [TestCase("string.GetHashCode([])", 0)]
    [TestCase("string.GetHashCode((System.ReadOnlySpan<char>)[a, b])", 2)]
    public async Task StringGetHashCodeSpanCollectionLowersWithOpaqueEffects(string expression, int count)
    {
        var (invocation, compilation, lowered, factory) = await LowerStringInstanceAsync("int", expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation)?.Collection.Elements.Length, Is.EqualTo(count));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);

        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(call.Arguments.Length, Is.EqualTo(count));
        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("string.Concat(System.MemoryExtensions.AsSpan(s), [a, b])", 3)]
    [TestCase("string.Concat(System.MemoryExtensions.AsSpan(s), System.MemoryExtensions.AsSpan(s), [a, b])", 4)]
    public async Task StringConcatCharSpanOverloadsLowerWithOpaqueEffects(string expression, int callArguments)
    {
        var (invocation, compilation, lowered, factory) = await LowerStringInstanceAsync("string", expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation)?.Collection.Elements.Length, Is.EqualTo(2));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var concatCall = calls.Last();
        Assert.That(concatCall.Arguments.Length, Is.EqualTo(callArguments));
        Assert.That(IrOpaqueCallSite.Effects(factory, concatCall.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("string.GetHashCode([.. new[] { a }, b])")]
    [TestCase("string.GetHashCode(new System.ReadOnlySpan<char>(new[] { a, b }))")]
    [TestCase("string.GetHashCode(System.MemoryExtensions.AsSpan(s))")]
    public async Task StringGetHashCodeKeepsSpreadAndNonCollectionExpressionsOutsideTheRule(string expression)
    {
        var (invocation, compilation, _, _) = await LowerStringInstanceAsync("int", expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation), Is.Null);
    }

    [Test]
    public async Task StringGetHashCodePreservesDynamicElementSideEffectsAndConservativeCallEffects()
    {
        var (invocation, compilation, lowered, factory) = await LowerStringInstanceAsync("int", "string.GetHashCode([a, (char)((dynamic)s).GetSeparator(ref s)])");

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation), Is.Not.Null);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Last().Arguments.Length, Is.EqualTo(2));
        Assert.That(IrOpaqueCallSite.Effects(factory, calls.Last().Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(calls.Length, Is.GreaterThan(1));
    }

    private static Task<(
        IInvocationOperation Invocation,
        Compilation Compilation,
        FrontendProgramLoweringResult Lowered,
        IrFactory Factory
    )> LowerSplitAsync(string expression) => LowerStringInstanceAsync("string[]", expression);

    private static async Task<(
        IInvocationOperation Invocation,
        Compilation Compilation,
        FrontendProgramLoweringResult Lowered,
        IrFactory Factory
    )> LowerStringInstanceAsync(string returnType, string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var source = "public static class Subject { public static " + returnType + " Target(string s, char a, char b) => " + expression + "; }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "string-split.cs");
        var directory = Directory
            .GetDirectories(DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref", "10.*")
            .Order(StringComparer.Ordinal)
            .Last();
        var references = Directory
            .GetFiles(Path.Combine(directory, "ref", "net10.0"), "*.dll")
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "StringSplitSubject",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var invocation = (IInvocationOperation)model.GetOperation(method.ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        var graph = ControlFlowGraph.Create(method, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        return (invocation, compilation, lowered, factory);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenuineCSharp13ParamsCollectionKeepsExpandedShadowCallOutsideAdmission(bool expanded)
    {
        var source =
            "public static class Subject { public static int Target() => Helper("
            + (expanded ? "1, 2" : "null")
            + "); public static int Helper(params System.Collections.Generic.IEnumerable<int> values) => 17; }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "params-collection.cs");
        var compilation = CSharpCompilation.Create(
            "ParamsCollectionShadowSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );

        CompilationAssert.NoErrors(compilation);

        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);

        CompilationAssert.EmitSucceeded(emitted);

        var load = new AssemblyLoadContext("ParamsCollectionShadowSubject", isCollectible: true);
        try
        {
            image.Position = 0;
            var runtime = load.LoadFromStream(image).GetType("Subject")!;
            Assert.That(runtime.GetMethod("Target")!.Invoke(null, []), Is.EqualTo(17));
            Assert.That(runtime.GetMethod("Helper")!.Invoke(null, [null]), Is.EqualTo(17));
            var model = compilation.GetSemanticModel(tree);
            var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .ToImmutableArray();
            var targetSyntax = methods.Single(m => m.Identifier.ValueText == "Target");
            var helperSyntax = methods.Single(m => m.Identifier.ValueText == "Helper");
            var invocation = (IInvocationOperation)model.GetOperation(targetSyntax.ExpressionBody!.Expression)!;
            Assert.That(invocation.Instance, Is.Null);
            Assert.That(invocation.Arguments, Has.Length.EqualTo(1));
            Assert.That(invocation.TargetMethod.Parameters, Has.Length.EqualTo(1));
            var argument = invocation.Arguments[0];
            var parameter = invocation.TargetMethod.Parameters[0];
            Assert.That(parameter.IsParams, Is.True);
            Assert.That(parameter.RefKind, Is.EqualTo(RefKind.None));
            Assert.That(parameter.Type.TypeKind, Is.EqualTo(TypeKind.Interface));
            Assert.That(parameter.Type, Is.Not.InstanceOf<IArrayTypeSymbol>());
            Assert.That(CSharpOperationSemantics.IsValueDomain(parameter.Type), Is.True);
            Assert.That(argument.Parameter!.Ordinal, Is.Zero);
            Assert.That(SymbolEqualityComparer.Default.Equals(argument.Parameter.ContainingSymbol, invocation.TargetMethod), Is.True);
            Assert.That(argument.ArgumentKind, Is.EqualTo(expanded ? ArgumentKind.ParamCollection : ArgumentKind.Explicit));
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(targetSyntax)!);
            var policyCalls = 0;
            bool PreserveActualHelper(IMethodSymbol method)
            {
                ArgumentNullException.ThrowIfNull(method);
                policyCalls++;
                return SymbolEqualityComparer.Default.Equals(method, invocation.TargetMethod.OriginalDefinition);
            }
            var graph = ControlFlowGraph.Create(targetSyntax, model)!;
            var shadow = RoslynProgramLowering.LowerShadowSourceBody(graph, context, PreserveActualHelper, default);
            Assert.That(shadow.IsShadowCallSkeleton, Is.True);
            Assert.That(shadow.IsExact, Is.False);
            Assert.That(shadow.ConstructionLimitExceeded, Is.False);
            Assert.That(policyCalls, Is.EqualTo(expanded ? 0 : 1));
            Assert.That(shadow.Classification.IsExact, Is.EqualTo(!expanded));
            Assert.That(shadow.PreservedSourceCalls, Has.Count.EqualTo(expanded ? 0 : 1));
            if (expanded)
            {
                Assert.That(shadow.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
            }
            var helperContext = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(helperSyntax)!);
            var helperGraph = ControlFlowGraph.Create(helperSyntax, model)!;
            var direct = RoslynProgramLowering.LowerCandidate(helperGraph, helperContext);
            Assert.That(direct.IsExact, Is.True);
            Assert.That(direct.ConstructionLimitExceeded, Is.False);
            var replay = new IrProgramInterpreter(factory).Execute(
                direct.Program,
                ImmutableDictionaryCapture.Create(
                    helperContext.Parameters,
                    p => p.Entry,
                    p => factory.CreateNullValue(factory.GetVariableInfo(p.Entry).Type)
                )
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
        }
        finally
        {
            load.Unload();
        }
    }
}
