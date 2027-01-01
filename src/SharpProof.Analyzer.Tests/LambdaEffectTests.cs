using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class LambdaEffectTests
{
    private const string Usings = "using SharpProof.Attributes; ";
    private static readonly string[] Ids = ["SP0002", "SP0045", "SP0046", "SP0047"];

    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] static (int x) => x + 1; } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] static async () => { System.Func<int> g = static () => 1; return g; }; } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] (int x) => { var y = x; return y * 2; }; } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { private static readonly System.Func<int, int> F = [EnforcePure] (int x) => x + 1; }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { void Owner() { var f = [EnforcePure] (int x) => x + 1; } Owner(); } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { public static int State; public static void Configure() { var f = [EnforcePure] static (int x) => { State = x; return x; }; } }",
        new[] { "SP0002" }
    )]
    [TestCase(
        "public struct Cell { public int Value; } public static class Subject { public static void Configure() { "
            + "var f = [EnforcePure] static (ref Cell cell) => cell.Value; } }",
        new string[0]
    )]
    [TestCase(
        "public struct Cell { public int Value; } public static class Subject { public static void Configure() { "
            + "var f = [EnforcePure] static (ref Cell cell, Cell replacement) => { cell = replacement; }; } }",
        new[] { "SP0002" }
    )]
    [TestCase(
        "public struct Cell { public int Value; } public static class Subject { public static void Configure() { "
            + "var f = [EnforcePure] static (out Cell cell) => { cell = default; }; } }",
        new[] { "SP0002" }
    )]
    [TestCase(
        "public ref struct State { public int Count; } public interface ISink { void Write(ref State state); } "
            + "public static class Subject { public static void Configure(ISink sink) { "
            + "var f = [EnforcePure] (ref State state) => sink.Write(ref state); } }",
        new[] { "SP0002" }
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [ZeroAllocations] static () => new object(); } }",
        new[] { "SP0045" }
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] static (string x) => (x!); } }",
        new string[0]
    )]
    [TestCase(
        "public sealed class Box { public int Value; } public static class Subject { public static void Configure() { var f = [ZeroAllocations] static () => new Box { Value = 1 }; } }",
        new[] { "SP0045" }
    )]
    [TestCase(
        "public sealed class Subject { private int n; public void Configure() { var f = [EnforcePure] (int x) => x + n; } }",
        new string[0]
    )]
    [TestCase(
        "public sealed class Subject { public int N; public void Configure() { var f = [EnforcePure] (int x) => { this.N = x; }; } }",
        new[] { "SP0002" }
    )]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] (int x) => x + k; } }", new string[0])]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] async (int x) => x + k; } }", new string[0])]
    [TestCase("public sealed class C { private int n; public void M(int k) { var f = [EnforcePure] (int x) => x + n + k; } }", new string[0])]
    [TestCase("public static class C { public static void M(int k) { int n = k; var f = [DoesNotThrow] () => 1 / n; } }", new[] { "SP0046" })]
    [TestCase("public sealed class C { public int n; public static void M(C o) { var f = [EnforcePure] (int x) => { o.n = x; }; } }", new[] { "SP0002" })]
    [TestCase("public static class C { public static int State; public static void M(int k) { var f = [EnforcePure] async () => { await System.Threading.Tasks.Task.Yield(); State = k; }; } }", new[] { "SP0002" })]
    [TestCase("public static class C { public static void M(int[] a) { foreach (int n in a) { var f = [EnforcePure] () => n; } } }", new string[0])]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] async (int x) => { System.Func<int> g = () => x; return g; }; } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { var f = [EnforcePure] (int x) => { System.Func<int> g = () => x; return g(); }; } }",
        new[] { "SP0002" }
    )]
    public async Task ALambdaWithBoundInputsIsAnalyzed(string source, string[] expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, [.. expected]);
    }

    [TestCase("int F(int n) => amount + n + this.Offset;", true)]
    [TestCase("string text = amount.ToString(); int F(int n) => text.Length + n;", true)]
    [TestCase("int F(int n) => n + amount++;", false)]
    [TestCase("int F(int n) => n + amount; System.Action edit = () => amount++;", false)]
    public async Task AStandaloneLocalFunctionBindsOnlyStableEnclosingInputs(string body, bool supported)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            "public class C { public int Offset; public void M(int amount) { " + body + " } }", Ids);
        CompilationAssert.NoErrors(compilation);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = compilation.SyntaxTrees.Single();
        var local = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var method = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(local, token)!;

        var (lowered, gap) = AdvisoryLowering.Lower(compilation, method, local, token);

        Assert.That(lowered != null, Is.EqualTo(supported), gap);
        Assert.That(gap, Is.EqualTo(supported ? null : "UnsupportedCallable"));
    }

    [TestCase("System.Action f = [EnforcePure] static async () => { };", "SP0002")]
    [TestCase("var f = [ZeroAllocations] static async () => 1;", "SP0045")]
    [TestCase("var f = [EnforcePure] static async () => { await System.Threading.Tasks.Task.CompletedTask; State = 1; };", "SP0002")]
    [TestCase("var f = [DoesNotThrow] static async (int x) => 10 / x;", "SP0046")]
    [TestCase("System.Action f = [DoesNotThrow] static async () => { throw new System.InvalidOperationException(); };", "SP0047")]
    [TestCase("System.Action f = [AllowedExceptions(typeof(System.InvalidOperationException))] static async () => { };", "SP0047")]
    [TestCase("var f = [DoesNotThrow] static async (System.Threading.Tasks.Task task) => { await task; };", "SP0046")]
    public async Task AnAsyncLambdaUsesTheEffectsOfItsOwnBodyAndBuilder(string declaration, string expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(expected);

        var source = Usings + "public static class C { public static int State; public static void Configure() { " + declaration + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, [expected]);
        if (expected == "SP0047")
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:AsyncExceptionEffects");
        }
    }

    [Test]
    public async Task AnUnresolvedExceptionClaimDoesNotHideAnImpureBuilder()
    {
        var source =
            Usings
            + "public static class C { public static void Configure() { "
            + "System.Action f = [EnforcePure, DoesNotThrow] static async () => { }; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0002", "SP0047"]);
    }

    [TestCase("", "", true)]
    [TestCase("", "", true, true)]
    [TestCase("", "Contract.Requires(x > 0);", false)]
    [TestCase("static Helper() { System.Console.WriteLine(); }", "", true)]
    [TestCase("static Helper() { System.Console.WriteLine(); }", "Contract.Requires(x > 0);", false)]
    public async Task AnUnexpandedCallInALambdaKeepsEveryEffect(string initializer, string contract, bool admitted, bool expanded = false)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentNullException.ThrowIfNull(contract);

        var member = expanded
            ? "public static int Read(params object[] a) => a.Length;"
            : "public static T[] Read<T>(int x) { " + contract + " return new T[x]; }";
        var callText = expanded ? "Helper.Read(x, x++)" : "Helper.Read<int>(x)";
        var source =
            Usings
            + "public static class Helper { "
            + initializer
            + member
            + " } "
            + "public static class Subject { public static void Configure() { var f = static (int x) => "
            + callText
            + "; } }";
        var compilation = AnalyzerTestHost.CreateCompilation(source, Ids);

        CompilationAssert.NoErrors(compilation);

        var tree = compilation.SyntaxTrees.Single();
        var lambda = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LambdaExpressionSyntax>()
            .Single();
        var method = (IMethodSymbol)compilation.GetSemanticModel(tree).GetSymbolInfo(lambda).Symbol!;
        var (body, gap) = AdvisoryLowering.Lower(compilation, method, lambda, TestContext.CurrentContext.CancellationToken);

        Assert.That(body != null, Is.EqualTo(admitted), gap);
        if (body != null)
        {
            Assert.That(body.Lowering.SourceInitializationEffectsComplete, Is.EqualTo(initializer.Length == 0));
            var instructions = body.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
            if (expanded)
            {
                Assert.That(instructions.OfType<IrAllocationInstruction>().Any(item => item.Length != null), Is.True);
            }
            var call = instructions.OfType<IrCallInstruction>().Single();
            Assert.That(body.Locate(call.Operation)?.SourceSpan, Is.EqualTo(lambda.Body.Span));
            Assert.That(IrOpaqueCallSite.Effects(body.Program.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(body.Program.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("void Fire()", "", "Fire()")]
    [TestCase(
        "System.Threading.Tasks.ValueTask Fire<T>(System.Threading.Tasks.ValueTask<T> task)",
        "System.Threading.Tasks.ValueTask<int> v",
        "Fire(v)"
    )]
    public async Task DetachedAsyncCallsInLambdasCanAllocate(string signature, string parameter, string call)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(call);

        var source =
            Usings
            + "public static class C { static async "
            + signature
            + " { await System.Threading.Tasks.Task.Yield(); } "
            + "public static void Configure() { var f = [ZeroAllocations] static ("
            + parameter
            + ") => { "
            + call
            + "; }; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0045"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Fire(");
    }

    [Test]
    public async Task ACallThatMayNotReturnIsTheFirstPossibleAllocation()
    {
        var source =
            Usings
            + "public static class C { static T[] Stop<T>() { throw new System.Exception(); } "
            + "public static void Configure() { var f = [ZeroAllocations] static () => { "
            + "var data = Stop<int>(); return new object(); }; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0045"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Stop<int>()");
    }

    [TestCase(
        "public static class Subject { public static int State; public static void Configure() { "
            + "var f = [EnforcePure] static (int x) => { Contract.Requires(x > 0); if (x <= 0) { State = x; } return x; }; } }"
    )]
    [TestCase(
        "public static class Subject { public static int State; public static void Configure() { "
            + "var f = [EnforcePure] static ([Positive] int x) => { if (x <= 0) { State = x; } return x; }; } }"
    )]
    public async Task ALambdaPreconditionIsNotAssumed(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:UnsupportedCallable");
    }

    [TestCase(
        "public sealed class Subject { private int n; public void Configure() { int Read() => n; var f = [EnforcePure] () => n + Read(); } }"
    )]
    [TestCase(
        "public static class Subject { public static void Configure() { int k = 0; var f = [EnforcePure] () => { k++; return k; }; } }"
    )]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] () => k; k++; } }")]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] () => k; System.Action a = () => k++; } }")]
    [TestCase("public static class C { public static void M(int k) { int n = k; var f = [EnforcePure] () => n; System.Action a = () => n++; } }")]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] () => k; System.Threading.Interlocked.Increment(ref k); } }")]
    [TestCase("public static class C { public static void M(int k) { ref int z = ref k; var f = [EnforcePure] () => k; z++; } }")]
    [TestCase("public static class C { public static void M(int k) { var f = [EnforcePure] () => k; void Edit() { k++; } Edit(); } }")]
    public async Task ALambdaWithUnmodeledStorageStaysIncomplete(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:UnsupportedCallable");
    }

    [Test]
    public async Task ALocalFunctionReadingAnUnmodeledReceiverStillReportsIncompleteAnalysis()
    {
        const string source =
            "public sealed class Subject { private int n; public void Configure() { var f = [EnforcePure] () => { int Read() => n; return Read(); }; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:Lowering:UnsupportedOperationKind");
    }
}
