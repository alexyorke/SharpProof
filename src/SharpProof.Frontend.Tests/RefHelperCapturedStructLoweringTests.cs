using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Family slice C1 tranche 2 (UnsupportedOperationKind: AnonymousFunction,
// sole 5,418): synchronous lambdas that pass a captured modeled-struct cell
// by ref/out to a synchronous source helper. The cell is a forgettable
// modeled struct (#1779), so invalidating it at callback boundaries covers
// helper writes exactly as for direct writes. Framework out targets and
// structs with mutable reference fields remain refused.
[TestFixture]
public sealed class RefHelperCapturedStructLoweringTests
{
    [TestCase("Managed m = default; sink(() => { Bump(ref m); return 0; }); return m.Value;", "", "m")]
    [TestCase("Managed m = default; int other = n; sink(() => { Bump2(ref m, ref other); return 0; }); return m.Value + other;", "", "m,other")]
    [TestCase("Managed m = default; System.Func<int> f = () => { Bump(ref m); return m.Value; }; f(); return m.Value;", "", "m")]
    [TestCase("Managed m = default; Helper.Run(() => { Bump(ref m); return 0; }); return m.Value;", "", "m")]
    [TestCase("Managed m = default; sink(() => { Init(out m); return 0; }); return m.Value;", "", "m")]
    [TestCase("sink(() => { Bump(ref m); return 0; }); return m.Value;", ", Managed m", "m")]
    [TestCase("int x = n; sink(() => { BumpInt(ref x); return 0; }); return x;", "", "x")]
    [TestCase("Managed m = default; sink(() => { m.Value++; return 0; }); return m.Value;", "", "m")]
    public async Task RefHelperWritesToCapturedStructCellsLower(string body, string parameters, string expectedForgotten)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(expectedForgotten);

        var (lowered, forgotten, abstention) = await LowerAsync(body, parameters);

        Assert.That(lowered, Is.True, abstention);
        Assert.That(forgotten, Is.EquivalentTo(expectedForgotten.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [TestCase("ArrayHolder m = default; sink(() => { BumpArray(ref m); return 0; }); return m.Value;")]
    [TestCase("ObjectHolder m = default; sink(() => { BumpObject(ref m); return 0; }); return m.Value;")]
    [TestCase("Managed m = default; sink(() => { int.TryParse(\"1\", out m.Value); return 0; }); return m.Value;")]
    public async Task RefWritesOutsideTheRuleRemainRefused(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (lowered, _, abstention) = await LowerAsync(body);

        Assert.That(lowered, Is.False, abstention);
    }

    private static async Task<(bool Lowered, string[] Forgotten, string Abstention)> LowerAsync(string body, string parameters = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public struct Managed { public int Value; public string Text; } "
                + "public struct ArrayHolder { public int Value; public int[] Data; } "
                + "public struct ObjectHolder { public int Value; public object O; } "
                + "public static class Helper { public static int Run(System.Func<int> f) => f(); } "
                + "public static class C { public static int Target(int n, System.Action<System.Func<int>> sink"
                + parameters
                + ") { "
                + body
                + " } static void Bump(ref Managed m) { m.Value++; } "
                + "static void Bump2(ref Managed m, ref int other) { m.Value++; other++; } "
                + "static void Init(out Managed m) { m = new Managed(); } "
                + "static void BumpInt(ref int x) { x++; } "
                + "static void BumpArray(ref ArrayHolder m) { m.Value++; } "
                + "static void BumpObject(ref ObjectHolder m) { m.Value++; } }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "RefHelperCapturedStruct",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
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
