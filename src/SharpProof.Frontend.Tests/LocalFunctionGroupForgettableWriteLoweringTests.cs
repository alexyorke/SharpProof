using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Local-function groups whose captured cell is changed by a receiver
// instance call, a direct write, or a coalesce assignment: the per-use
// Forgettable verdict the lambda classifier admits. Every changing use of
// a written capture must classify Scalar or Forgettable under that
// classifier (no storage-kind pre-gate: reference and type-parameter cells
// written directly classify Forgettable in the classifier's fallback
// branch and are forgotten by the owner scan, which treats local method
// groups like lambdas); the owner tracks the cell and forgets it at
// callback boundaries exactly as for a lambda body write. Ref/out source
// helpers stay refused here (the shared helper shape requires
// anonymous-function containment), as do mutating getters (their lambda
// twins are refused today), mutable-reference-field structs, framework
// ref/out targets, and string cells (Unread in the classifier itself).
[TestFixture]
public sealed class LocalFunctionGroupForgettableWriteLoweringTests
{
    [TestCase("Managed m = default; int Inner() => m.Bump(); System.Func<int> f = Inner; sink(f); return m.Value;", "receiver call")]
    public async Task ReceiverCallInLocalFunctionGroupLowers(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        var (lowered, forgotten, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.True, abstention);
        Assert.That(forgotten, Is.EquivalentTo(new[] { "m" }), shape);
    }

    [TestCase("Managed m = default; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); return m.Bump(); } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return m.Value;", "async receiver call")]
    public async Task AsyncReceiverCallInLocalFunctionGroupLowers(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        var (lowered, _, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.True, abstention + " [" + shape + "]");
    }

    [TestCase("object o = new object(); int Inner() { o = new object(); return 1; } System.Func<int> f = Inner; sink(f); return o == null ? 0 : 1;", "reference direct write forgotten")]
    public async Task ReferenceDirectWriteInLocalFunctionGroupLowers(string body, string shape)
    {
        var (lowered, forgotten, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.True, abstention);
        Assert.That(forgotten, Is.EquivalentTo(new[] { "o" }), shape);
    }

    [TestCase("object o = null; int Inner() { o ??= new object(); return 1; } System.Func<int> f = Inner; sink(f); return o == null ? 0 : 1;", "reference coalesce forgotten")]
    [TestCase("int x = 0; object o = null; int Inner() { x++; o = new object(); return x; } System.Func<int> f = Inner; sink(f); return x + (o == null ? 0 : 1);", "mixed scalar and reference forgotten")]
    public async Task ReferenceCoalesceAndMixedWritesInLocalFunctionGroupLower(string body, string shape)
    {
        var (lowered, forgotten, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.True, abstention + " [" + shape + "]");
        Assert.That(forgotten, Is.EquivalentTo(shape.StartsWith("mixed", StringComparison.Ordinal) ? new[] { "x", "o" } : new[] { "o" }), shape);
    }

    [TestCase("Managed m = default; int Inner() { H.Bump(ref m); return m.Value; } System.Func<int> f = Inner; sink(f); return m.Value;", "ref helper")]
    [TestCase("string s = \"a\"; int Inner() { s = \"b\"; return s.Length; } System.Func<int> f = Inner; sink(f); return s.Length;", "string direct write")]
    [TestCase("GetterStruct m = default; int Inner() => m.Count; System.Func<int> f = Inner; sink(f); return m.Count;", "mutating getter")]
    [TestCase("ManagedHolder m = default; int Inner() => m.Bump(); System.Func<int> f = Inner; sink(f); return m.Value;", "mutable reference field")]
    [TestCase("Managed m = default; int Inner() { int.TryParse(\"1\", out m.Value); return m.Value; } System.Func<int> f = Inner; sink(f); return m.Value;", "framework out")]
    public async Task ForgettableWritesOutsideTheRuleStayRefused(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        var (lowered, _, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.False, abstention + " [" + shape + "]");
    }

    [TestCase("int Inner() { cell = default; return 1; } System.Func<int> f = Inner; sink(f); return cell.Bump();", "type-parameter direct write")]
    [TestCase("async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); cell = default; return 1; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return cell.Bump();", "type-parameter direct write after await")]
    public async Task TypeParameterDirectWriteInLocalFunctionGroupLowers(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        var (lowered, forgotten, abstention) = await LowerGenericAsync(body);

        Assert.That(lowered, Is.True, abstention + " [" + shape + "]");
        Assert.That(forgotten, Is.EquivalentTo(new[] { "cell" }), shape);
    }

    private static Task<(bool Lowered, string[] Forgotten, string Abstention)> LowerAsync(string body)
    {
        return LowerMethodAsync(
            "public static int Target(int n, System.Action<System.Func<int>> sink) { " + body + " }");
    }

    private static Task<(bool Lowered, string[] Forgotten, string Abstention)> LowerGenericAsync(string body)
    {
        return LowerMethodAsync(
            "public static int Target<T>(T cell, System.Action<System.Func<int>> sink) where T : IMutator { " + body + " }");
    }

    private static async Task<(bool Lowered, string[] Forgotten, string Abstention)> LowerMethodAsync(string method)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class Holder { public int Count; } "
                + "public struct Managed { public int Value; public string Text; public int Bump() => ++Value; } "
                + "public struct ManagedHolder { public int Value; public Holder H; public int Bump() => ++Value; } "
                + "public struct GetterStruct { private int _v; public int Count { get { return ++_v; } } } "
                + "public interface IMutator { int Bump(); } "
                + "public struct Impl : IMutator { public int Value; public int Bump() => ++Value; } "
                + "public static class H { public static void Bump(ref Managed m) { m.Value++; } } "
                + "public static class C { "
                + method
                + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "LocalFunctionGroupForgettableWrite",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var methodSyntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(methodSyntax, token)!)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(methodSyntax, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );
        if (!lowered.Classification.IsExact)
        {
            return (false, [], lowered.Classification.Abstention.ToString());
        }
        var names = context.Variables.ToDictionary(static binding => binding.Variable, static binding => binding.Symbol.Name);
        var forgotten = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Where(assign =>
                assign.Value is IrVariableTerm { Variable: var source }
                && factory.GetString(factory.GetVariableInfo(source).Name).StartsWith("reference-alias:", StringComparison.Ordinal)
            )
            .Select(assign => names[assign.Target])
            .Distinct()
            .ToArray();
        return (true, forgotten, "None");
    }
}
