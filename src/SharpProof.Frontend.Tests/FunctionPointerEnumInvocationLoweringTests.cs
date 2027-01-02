using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FunctionPointerEnumInvocationLoweringTests
{
    private const string SupportingTypes = """
        public enum Colors { Red = 0, Green = 2, Blue = 4 }
        public enum BigColors : long { None = 0, Many = 5000000000 }
        public enum SmallColors : byte { None = 0, Few = 3 }
        """;

    [TestCase("public static Colors Target(delegate*<Colors> callback) => callback();")]
    [TestCase("public static Colors Target(delegate*<int, Colors> callback, int x) => callback(x);")]
    [TestCase("public static Colors Target(delegate* unmanaged[Cdecl]<int, Colors> callback, int x) => callback(x);")]
    [TestCase("public static Colors Target(delegate*<Colors, Colors> callback, Colors shade) => callback(shade);")]
    [TestCase("public static Colors Target(delegate*<Colors, int, Colors> callback, Colors shade, int x) => callback(shade, x);")]
    [TestCase("public static BigColors Target(delegate*<int, BigColors> callback, int x) => callback(x);")]
    [TestCase("public static SmallColors Target(delegate*<int, SmallColors> callback, int x) => callback(x);")]
    [TestCase("public static Colors Target(delegate*<in int, Colors> callback, int x) => callback(in x);")]
    [TestCase("public static int Target(delegate*<Colors> callback) { Colors shade = callback(); return shade == Colors.Blue ? 4 : 0; }")]
    [TestCase("public static int Target(delegate*<int> callback) => callback();")]
    [TestCase("public static void Target(delegate*<void> callback) => callback();")]
    [TestCase("public static long Target(delegate*<int, long> callback) => callback(1);")]
    [TestCase("public static string Target(delegate*<string> callback) => callback();")]
    [TestCase("public static void Target(delegate*<System.Span<int>, void> callback, System.Span<int> data) => callback(data);")]
    [TestCase("public static int Target(delegate*<System.Span<int>, void> callback) { System.Span<int> s = stackalloc int[2]; s[0] = 42; callback(s); return s[0]; }")]
    [TestCase("public static System.Span<int> Target(delegate*<System.Span<int>> callback) => callback();")]
    [TestCase("public static void Target(delegate*<System.ReadOnlySpan<int>, void> callback, System.ReadOnlySpan<int> data) => callback(data);")]
    [TestCase("public static void Target(delegate*<int[][], void> callback, int[][] data) => callback(data);")]
    [TestCase("public static int[][] Target(delegate*<int[][]> callback) => callback();")]
    [TestCase("public static double Target(delegate*<double, double> callback, double x) => callback(x);")]
    [TestCase("public static int Target(delegate*<void*, int> callback, void* p) => callback(p);")]
    public async Task FunctionPointerInvocationReturningEnumLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, context) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(call =>
            context.Factory.GetString(context.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:function-pointer-dispatch");
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("public static int Target(delegate*<ref int> callback) => callback();")]
    [TestCase("public static int Target(delegate*<ref readonly int> callback) => callback();")]
    [TestCase("public static void Target(delegate*<ref System.Span<int>, void> callback, ref System.Span<int> data) => callback(ref data);")]
    [TestCase("public static void Target(delegate*<in System.Span<int>, void> callback, System.Span<int> data) => callback(in data);")]
    public async Task FunctionPointerInvocationReturningByRefRemainsRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    private static CSharpCompilation Compile(string subjectDeclaration)
    {
        var source = SupportingTypes + "\n" + subjectDeclaration;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "funcptr-enum-subject.cs");
        var compilation = CSharpCompilation.Create(
            "FunctionPointerEnumInvocationSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }

    private static async Task<(FrontendProgramLoweringResult Result, TotalLoweringContext Context)> LowerMemberAsync(string member)
    {
        var compilation = Compile("public static unsafe class Subject { " + member + " }");
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var methodSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "Target");
        var symbol = model.GetDeclaredSymbol(methodSyntax, TestContext.CurrentContext.CancellationToken)!;
        var graph = ControlFlowGraph.Create(methodSyntax, model, TestContext.CurrentContext.CancellationToken)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );
        return (lowered, context);
    }
}
