using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class CompilerStructuralIdentityWorkflowTests
{
    [Test]
    public async Task NamedContainerUsesItsDocumentationIdentityAcrossSourcePaths()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await ContainerIdAsync("internal", "first.cs"), Is.EqualTo("T:Subject"));
            Assert.That(await ContainerIdAsync("internal", "second.cs"), Is.EqualTo("T:Subject"));
        }
    }

    [Test]
    public async Task FileLocalContainerRetainsItsSourceScopeInStructuralIdentity()
    {
        var first = await ContainerIdAsync("file", "first.cs");
        var repeated = await ContainerIdAsync("file", "first.cs");
        var second = await ContainerIdAsync("file", "second.cs");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Does.StartWith("sps1:"));
            Assert.That(first, Has.Length.EqualTo(69));
            Assert.That(repeated, Is.EqualTo(first));
            Assert.That(second, Is.Not.EqualTo(first));
        }
    }

    [Test]
    public async Task FunctionPointerConventionIdentityPreservesParameterRolesAcrossRenames()
    {
        var first = await PointerFingerprintAsync("Cdecl, SuppressGCTransition", "pointer");
        var renamed = await PointerFingerprintAsync("Cdecl, SuppressGCTransition", "renamed");
        var different = await PointerFingerprintAsync("Stdcall, SuppressGCTransition", "pointer");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Has.Length.EqualTo(64));
            Assert.That(renamed, Is.EqualTo(first));
            Assert.That(different, Is.Not.EqualTo(first));
        }
    }

    private static async Task<string> ContainerIdAsync(string modifier, string path)
    {
        System.ArgumentNullException.ThrowIfNull(modifier);
        System.ArgumentNullException.ThrowIfNull(path);
        var compilation = AnalyzerTestHost.CreateCompilation($"{modifier} class Subject {{ }}", [], filePath: path);
        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Single();
        var type = compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration)!;
        return SemanticClaimIdentity.CreateContainerId(type);
    }

    private static async Task<string> PointerFingerprintAsync(string conventions, string parameter)
    {
        System.ArgumentNullException.ThrowIfNull(conventions);
        System.ArgumentNullException.ThrowIfNull(parameter);
        var compilation = AnalyzerTestHost.CreateCompilation(
            $$"""
            using SharpProof.Attributes;
            internal static unsafe class Subject {
                internal static void Identity(delegate* unmanaged[{{conventions}}]<int, int> {{parameter}}) {
                    Contract.Ensures({{parameter}} != null);
                }
            }
            """,
            []
        );
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var method = (IMethodSymbol)model.GetDeclaredSymbol(declaration)!;
        var syntax = declaration.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var invocation = (IInvocationOperation)model.GetOperation(syntax)!;
        return SemanticClaimIdentity.CreateInvocationFingerprint(invocation, method, method, usesCompanion: false);
    }
}
