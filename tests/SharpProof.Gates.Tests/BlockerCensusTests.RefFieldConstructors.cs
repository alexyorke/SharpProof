using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [Test]
    public void LockHolderConstructorsRetainTheCallerLocations()
    {
        const string source = """
            using System.Runtime.CompilerServices;
            public struct Gate
            {
                private readonly int[] counts;
                public readonly struct Token { public readonly int Id; }
            }
            public readonly ref struct Guard
            {
                private readonly ref readonly Gate gate;
                private readonly Gate.Token token;
                public Guard(ref readonly Gate gate, Gate.Token token)
                {
                    this.token = token;
                    this.gate = ref gate;
                }
            }
            public readonly ref struct ExtendedGuard
            {
                private readonly ref readonly Gate gate;
                private readonly Gate.Token token;
                private readonly ref int element;
                public ExtendedGuard(ref readonly Gate gate, Gate.Token token)
                    : this(in gate, token, ref Unsafe.NullRef<int>()) { }
                private ExtendedGuard(ref readonly Gate gate, Gate.Token token, ref int element)
                {
                    this.token = token;
                    this.gate = ref gate;
                    this.element = ref element;
                }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census-ref-fields",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var constructors = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().ToArray();
        Assert.That(constructors, Has.Length.EqualTo(3));
        foreach (var declaration in constructors)
        {
            var labels = BlockerCensus.Blockers(compilation, declaration, token);
            Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
        }
    }
}
