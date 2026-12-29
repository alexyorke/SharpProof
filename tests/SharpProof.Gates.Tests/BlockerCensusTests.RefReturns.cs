using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public sealed class C { int[] _items = new int[1]; public ref int this[int i] => ref _items[i]; }")]
    [TestCase("public sealed class C { int[] _items = new int[1]; public ref readonly int this[int i] => ref _items[i]; }")]
    [TestCase("public sealed class C { int _value; public ref int Value => ref _value; }")]
    [TestCase("public sealed class C { int _value; public ref readonly int Value => ref _value; }")]
    public void ReferenceReturningPropertiesAndIndexersLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census",
            [tree],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var declaration = tree.GetRoot(token).DescendantNodes().OfType<ArrowExpressionClauseSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public struct S { public int N; } public static int M(in S value) => Other(in value); static int Other(ref readonly S s) => s.N;")]
    [TestCase("public struct S { public int N; } public static int M(ref readonly S value) => Other(in value); static int Other(ref readonly S s) => s.N;")]
    [TestCase("public static int M(in int? value) => Other(in value); static int Other(ref readonly int? s) => s ?? 0;")]
    [TestCase("public struct S { public int N; } public static int M(ref S value) => Other(ref value); static int Other(ref readonly S s) => s.N;")]
    [TestCase("public class Box { public int value; } public static Box M(in int? value) => new Box { value = value ?? 0 };")]
    [TestCase("public struct S { public int N; } public class Box { public int value; } public static Box M(in S value) => new Box { value = value.N };")]
    [TestCase("public struct S { public int N; } public static void M(out S? a, in S? b, ref readonly S c) { a = b; }")]
    public void ReadOnlyAndNullableByRefParameterCombinationsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
