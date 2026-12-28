using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CompilationModelProviderTests
{
    [Test]
    public async Task CalleeGraphsAreSharedOnlyWithinTheSameModelAndDeclaration()
    {
        var tree = CSharpSyntaxTree.ParseText("static class C { static int A() => 1; static int B() => 2; }");
        var first = CreateCompilation("First", tree, TestMetadataReferences.Platform);
        var second = CreateCompilation("Second", tree, TestMetadataReferences.Platform);
        var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken)).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        var token = TestContext.CurrentContext.CancellationToken;
        var graph = CompilationModelProvider.GetCalleeGraph(first, methods[0], token);
        Assert.That(graph, Is.Not.Null);
        Assert.That(CompilationModelProvider.GetCalleeGraph(first, methods[0], token), Is.SameAs(graph));
        Assert.That(CompilationModelProvider.GetCalleeGraph(first, methods[1], token), Is.Not.SameAs(graph));
        var other = CompilationModelProvider.GetCalleeGraph(second, methods[0], token);
        Assert.That(other, Is.Not.SameAs(graph));
        Assert.That(other!.OriginalOperation.SemanticModel!.Compilation, Is.SameAs(second));
        Assert.Throws<OperationCanceledException>((Action)(() =>
            CompilationModelProvider.GetCalleeGraph(first, methods[0], new CancellationToken(canceled: true))));
    }

    [Test]
    public void ResolvesTreesFromNestedSourceCompilationReferences()
    {
        var leafTree = CSharpSyntaxTree.ParseText(
            "internal static class Leaf { internal static int Value => 1; }");
        var leaf = CreateCompilation("Leaf", leafTree, []);
        var middleTree = CSharpSyntaxTree.ParseText(
            "internal static class Middle { internal static int Value => 2; }");
        var middle = CreateCompilation(
            "Middle",
            middleTree,
            [leaf.ToMetadataReference()]);
        var rootTree = CSharpSyntaxTree.ParseText(
            "internal static class Root { internal static int Value => 3; }");
        var root = CreateCompilation(
            "Root",
            rootTree,
            [middle.ToMetadataReference()]);

        var rootModel = CompilationModelProvider.GetSemanticModel(
            root,
            rootTree);
        var leafModel = CompilationModelProvider.GetSemanticModel(
            root,
            leafTree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rootModel.Compilation, Is.SameAs(root));
            Assert.That(leafModel.Compilation, Is.SameAs(leaf));
        }
    }

    [Test]
    public void RepeatedRequestsForATreeShareOneModelPerCompilation()
    {
        var tree = CSharpSyntaxTree.ParseText("internal static class Subject { internal static int Value => 1; }");
        var first = CreateCompilation("First", tree, []);
        var second = CreateCompilation("Second", tree, []);

        var model = CompilationModelProvider.GetSemanticModel(first, tree);

        using (Assert.EnterMultipleScope())
        {
            // A compilation that no analyzer driver is attached to would otherwise bind again on every request.
            Assert.That(CompilationModelProvider.GetSemanticModel(first, tree), Is.SameAs(model));
            Assert.That(CompilationModelProvider.GetRootSemanticModel(first, tree), Is.SameAs(model));
            Assert.That(CompilationModelProvider.GetSemanticModel(second, tree), Is.Not.SameAs(model));
            Assert.That(CompilationModelProvider.GetSemanticModel(second, tree).Compilation, Is.SameAs(second));
        }
    }

    [Test]
    public void RejectsTreeOutsideCompilationReferenceClosure()
    {
        var root = CreateCompilation(
            "Root",
            CSharpSyntaxTree.ParseText(
                "internal static class Root { }"), []);
        var unrelated = CSharpSyntaxTree.ParseText(
            "internal static class Unrelated { }");

        var exception = Assert.Throws<ArgumentException>(
            (Action)(() =>
                CompilationModelProvider.GetSemanticModel(root, unrelated)));

        Assert.That(exception!.ParamName, Is.EqualTo("tree"));
    }

    [Test]
    public void RejectsTreeOwnedByMultipleSourceCompilations()
    {
        var sharedTree = CSharpSyntaxTree.ParseText(
            "internal static class Shared { }");
        var firstOwner = CreateCompilation("FirstOwner", sharedTree, []);
        var secondOwner = CreateCompilation("SecondOwner", sharedTree, []);
        var root = CreateCompilation(
            "Root",
            CSharpSyntaxTree.ParseText("internal static class Root { }"),
            [firstOwner.ToMetadataReference(),
            secondOwner.ToMetadataReference()]);

        var exception = Assert.Throws<ArgumentException>(
            (Action)(() =>
                CompilationModelProvider.GetSemanticModel(root, sharedTree)));

        Assert.That(exception!.ParamName, Is.EqualTo("tree"));
    }

    [Test]
    public void KeepsEquivalentRootCompilationsInSeparateOwnershipCaches()
    {
        var firstTree = CSharpSyntaxTree.ParseText(
            "internal static class Same { internal static int Value => 1; }");
        var secondTree = CSharpSyntaxTree.ParseText(
            "internal static class Same { internal static int Value => 1; }");
        var first = CreateCompilation("First", firstTree, []);
        var second = CreateCompilation("Second", secondTree, []);

        var firstModel = CompilationModelProvider.GetSemanticModel(
            first,
            firstTree);
        var secondModel = CompilationModelProvider.GetSemanticModel(
            second,
            secondTree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstModel.Compilation, Is.SameAs(first));
            Assert.That(secondModel.Compilation, Is.SameAs(second));
        }
    }

    [Test]
    public void RootModelUsesExplicitOwnerWhenTreeIsSharedWithReference()
    {
        var tree = CSharpSyntaxTree.ParseText("internal static class Shared { }");
        var dependency = CreateCompilation("Dependency", tree, []);
        var root = CreateCompilation("Root", tree, [dependency.ToMetadataReference()]);

        var model = CompilationModelProvider.GetRootSemanticModel(root, tree);
        var exception = Assert.Throws<ArgumentException>(
            (Action)(() => CompilationModelProvider.GetSemanticModel(root, tree)));

        Assert.That(model.Compilation, Is.SameAs(root));
        Assert.That(exception!.ParamName, Is.EqualTo("tree"));
    }

    [Test]
    public void RootModelRejectsTreeOwnedOnlyBySourceReference()
    {
        var dependencyTree = CSharpSyntaxTree.ParseText("internal static class Dependency { }");
        var dependency = CreateCompilation("Dependency", dependencyTree, []);
        var root = CreateCompilation("Root",
            CSharpSyntaxTree.ParseText("internal static class Root { }"),
            [dependency.ToMetadataReference()]);

        var exception = Assert.Throws<ArgumentException>(
            (Action)(() => CompilationModelProvider.GetRootSemanticModel(root, dependencyTree)));
        var referenceModel = CompilationModelProvider.GetSemanticModel(root, dependencyTree);

        Assert.That(exception!.ParamName, Is.EqualTo("tree"));
        Assert.That(referenceModel.Compilation, Is.SameAs(dependency));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RootModelRejectsNullArguments(bool nullCompilation)
    {
        var tree = CSharpSyntaxTree.ParseText("internal static class Root { }");
        var root = CreateCompilation("Root", tree, []);

        var exception = Assert.Throws<ArgumentNullException>(
            (Action)(() => CompilationModelProvider.GetRootSemanticModel(
                nullCompilation ? null! : root,
                nullCompilation ? tree : null!)));

        Assert.That(exception!.ParamName,
            Is.EqualTo(nullCompilation ? "compilation" : "tree"));
    }

    private static CSharpCompilation CreateCompilation(
        string name,
        SyntaxTree tree,
        ImmutableArray<MetadataReference> references)
    {
        if (references.IsDefault)
        { throw new ArgumentNullException(nameof(references)); }
        System.ArgumentNullException.ThrowIfNull(name);
        System.ArgumentNullException.ThrowIfNull(tree);
        return CSharpCompilation.Create(
            name,
            [tree],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary));
    }
}
