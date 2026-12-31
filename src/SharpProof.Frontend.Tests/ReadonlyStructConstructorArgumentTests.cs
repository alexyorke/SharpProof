using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReadonlyStructConstructorArgumentTests
{
    private const string Source = """
        public readonly struct Color
        {
            public readonly byte Red;
            public Color(byte red) => Red = red;
        }

        public readonly struct Glyph
        {
            private readonly Color? _ink;
            public Glyph(Color? ink) => _ink = ink;
            public Glyph WithInk(in Color? ink) => new Glyph(ink);
        }

        public readonly struct Binding
        {
            public readonly object Listener;
            public Binding(object listener) => Listener = listener;
        }

        public readonly struct Cell
        {
            public readonly Glyph Value;
            public readonly Binding? Input;

            public Cell(in Glyph value, in Binding? input)
            {
                Value = value;
                Input = input;
            }

            public Cell Target(in Color? ink) => new Cell(Value.WithInk(ink), Input);
        }
        """;

    [TestCase("Value.WithInk(ink), Input")]
    [TestCase("Value.WithInk(ink), in Input")]
    [TestCase("in Value, in Input")]
    public void AReadonlyReceiverFieldCanBePassedToAnInConstructor(string arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var lowered = Lower(Source.Replace("Value.WithInk(ink), Input", arguments, StringComparison.Ordinal));

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void AFieldOnAMutableReceiverReachesAnUnknownConstructor()
    {
        var lowered = Lower(Source.Replace("public readonly struct Cell", "public struct Cell", StringComparison.Ordinal));

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void AFieldOnAnotherStructReachesAnUnknownConstructor()
    {
        var lowered = Lower(Source.Replace(
            "Target(in Color? ink) => new Cell(Value.WithInk(ink), Input)",
            "Target(in Color? ink, Cell other) => new Cell(Value.WithInk(ink), other.Input)",
            StringComparison.Ordinal
        ));

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult Lower(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Cells",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var method = model.GetDeclaredSymbol(syntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(), method)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        return RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
    }
}
