using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Family slice C1 (UnsupportedOperationKind: AnonymousFunction, sole 5,418):
// synchronous lambdas capturing modeled structs that are managed only
// through value-copy fields (here: a string field). #1520 covered the same
// shapes for unmanaged structs; managed modeled structs were refused even
// for reads when the owner read the cell after exposure. A modeled struct
// whose transitive fields are scalars, strings, nullables of those, or
// nested value-copy structs shares no mutable storage with pre-exposure
// copies, so its closure cell can be forgotten at callback boundaries
// exactly like an unmanaged modeled struct. Structs with mutable
// reference fields (the negative case) remain refused.
[TestFixture]
public sealed class CapturedManagedStructLoweringTests
{
    [TestCase("Managed m = default; sink(() => { m.Value++; return 0; }); return m.Value;", "", "m")]
    [TestCase("Managed m = default; sink(() => { m = new Managed(); return 0; }); return m.Value;", "", "m")]
    [TestCase("Managed m = default; sink(() => m.Bump()); return m.Value;", "", "m")]
    [TestCase("Managed m = default; sink(() => m.Value); return m.Value;", "", "m")]
    [TestCase("Managed m = default; var copy = m; sink(() => m.Value = 1); return copy.Value + m.Value;", "", "m")]
    [TestCase("Managed m = default; sink(() => { (m.Value, m.Text) = (1, \"x\"); return 0; }); return m.Value;", "", "m")]
    [TestCase("sink(() => { m.Value++; return 0; }); return m.Value;", ", Managed m", "m")]
    [TestCase("sink(() => { m = new Managed(); return 0; }); return m.Value;", ", Managed m", "m")]
    [TestCase("PairManaged p = default; sink(() => ++p.Inner.Value); return p.Inner.Value;", "", "p")]
    [TestCase("ManagedAuto m = default; sink(() => { m.Count += n; return 0; }); return m.Count;", "", "m,n")]
    [TestCase("Managed m = default; System.Func<int> f = () => m.Value++; return m.Value;", "", "")]
    public async Task CapturedManagedModeledStructsLowerInSynchronousLambdas(string body, string parameters, string expectedForgotten)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(expectedForgotten);

        var (lowered, forgotten, abstention) = await LowerAsync(body, parameters);

        Assert.That(lowered, Is.True, abstention);
        Assert.That(forgotten, Is.EquivalentTo(expectedForgotten.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [TestCase("ManagedHolder m = default; sink(() => { m.Value++; return 0; }); return m.Value;")]
    [TestCase("ManagedHolder m = default; sink(() => { m.H.Count++; return 0; }); return m.H.Count;")]
    public async Task ManagedStructsWithMutableReferenceFieldsRemainRefused(string body)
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
            "public sealed class Holder { public int Count; } "
                + "public struct Managed { public int Value; public string Text; public int Bump() => ++Value; } "
                + "public struct ManagedHolder { public int Value; public Holder H; } "
                + "public struct PairManaged { public Managed Inner; } "
                + "public struct ManagedAuto { public int Count { get; set; } public string Text; } "
                + "public static class C { public static int Target(int n, System.Action<System.Func<int>> sink"
                + parameters
                + ") { "
                + body
                + " } }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CapturedManagedStruct",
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
