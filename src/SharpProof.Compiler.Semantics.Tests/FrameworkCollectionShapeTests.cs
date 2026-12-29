using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpProof.Frontend;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class FrameworkCollectionShapeTests
{
    // A type that joins this list gets the matching state model, so its
    // runtime behavior must be reviewed first.
    [Test]
    public void OnlyReviewedFrameworkTypesHaveModeledCollectionShapes()
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path).StartsWith("System", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create(
            "CollectionShapes",
            references: paths.Select(static path => MetadataReference.CreateFromFile(path))
        );
        var shapes = PublicTypes(compilation.GlobalNamespace)
            .SelectMany(static type => Shapes(type).Select(shape => shape + " " + type.ContainingNamespace + "." + type.MetadataName))
            .ToImmutableArray();

        Assert.That(
            shapes,
            Is.EquivalentTo(
                ImmutableArray.Create(
                    "Sequence System.Collections.Generic.List`1",
                    "Map System.Collections.Generic.Dictionary`2",
                    "Set System.Collections.Generic.HashSet`1",
                    "Stack System.Collections.Generic.Stack`1",
                    "Queue System.Collections.Generic.Queue`1",
                    "NonnegativeCount System.Collections.Generic.List`1",
                    "NonnegativeCount System.Collections.Generic.Stack`1",
                    "NonnegativeCount System.Collections.Generic.Queue`1"
                )
            )
        );
    }

    private static IEnumerable<string> Shapes(INamedTypeSymbol type)
    {
        if (CSharpOperationSemantics.IsFrameworkSequenceType(type))
        {
            yield return "Sequence";
        }
        if (CSharpOperationSemantics.IsFrameworkKeyedMapType(type))
        {
            yield return "Map";
        }
        if (CSharpOperationSemantics.IsFrameworkSetType(type))
        {
            yield return "Set";
        }
        if (CSharpOperationSemantics.IsFrameworkLifoStackType(type))
        {
            yield return "Stack";
        }
        if (CSharpOperationSemantics.IsFrameworkFifoQueueType(type))
        {
            yield return "Queue";
        }
        if (
            type.GetMembers("Count")
                .OfType<IPropertySymbol>()
                .Any(static count => count.GetMethod is { } getter && CSharpOperationSemantics.IsNonnegativeCollectionCount(getter))
        )
        {
            yield return "NonnegativeCount";
        }
    }

    private static IEnumerable<INamedTypeSymbol> PublicTypes(INamespaceSymbol container)
    {
        return container
            .GetTypeMembers()
            .Where(static type => type.DeclaredAccessibility == Accessibility.Public)
            .Concat(container.GetNamespaceMembers().SelectMany(PublicTypes));
    }
}
