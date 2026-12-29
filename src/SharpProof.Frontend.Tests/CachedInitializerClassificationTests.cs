using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CachedInitializerClassificationTests
{
    [TestCase("=> new(name, category, Category.Other);", "", true)]
    [TestCase("{ return new Item(name, category, Category.Other); }", "", true)]
    [TestCase("{ System.Console.WriteLine(); return new(name, category, Category.Other); }", "", false)]
    [TestCase("=> new(name, category, Category.Other);", "System.Console.WriteLine();", false)]
    [TestCase("=> new(System.Environment.MachineName, category, Category.Other);", "", false)]
    [TestCase("=> new(name, category, Category.Other);", "throw new System.Exception();", false)]
    public void FactoryInitializationChecksTheReturnedConstruction(string factory, string effects, bool safe)
    {
        var source = $$"""
            using System.Collections.Generic;
            public enum Category { Other }
            public readonly record struct Item
            {
                private Item(string name, object? category, Category kind)
                {
                    {{effects}}
                    Name = name;
                    CategoryValue = (int)kind;
                    Data = category;
                }
                public string Name { get; }
                public int CategoryValue { get; }
                public object? Data { get; }
                public static Item Make(string name, object? category = null) {{factory}}
            }
            public static class Cache
            {
                public static Item First { get; } = Item.Make("default");
                public static List<Item> All { get; } = new(1) { First };
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "Factory",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var result = TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("Cache")!, token);
        Assert.That(result, Is.EqualTo(safe ? InitializationEffect.FreshValues : InitializationEffect.Effectful));
    }

    [TestCase("default")]
    [TestCase("default!")]
    [TestCase("default(T)")]
    public async Task DefaultAssignmentDoesNotRunGenericTypeCode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var source = """
            public sealed class Cache<T>
            {
                private readonly T _value;
                private readonly System.Func<int> _failure;
                public bool CanContinue { get; }
                private Cache(System.Func<int> failure, bool canContinue)
                {
                    _failure = failure;
                    CanContinue = canContinue;
                    _value = VALUE;
                }
                public static Cache<T> Empty { get; } = new Cache<T>(() => System.Environment.ProcessorCount, false);
            }
            """.Replace("VALUE", value, StringComparison.Ordinal);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "CachedInitializer",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var symbol = compilation.GetTypeByMetadataName("Cache`1")!;
        var operation = compilation
            .GetSemanticModel(tree)
            .GetOperation((await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single(), token)!;
        var values = operation
            .Descendants()
            .OfType<ISimpleAssignmentOperation>()
            .Select(assignment =>
                $"{assignment.Value.Syntax}: {assignment.Value.Kind} / {assignment.Value.Type} / {assignment.Value.ConstantValue.HasValue}"
            );

        Assert.That(
            TypeInitialization.Classify(compilation, symbol, token),
            Is.EqualTo(InitializationEffect.FreshValues),
            string.Join(", ", values)
        );
    }
}
