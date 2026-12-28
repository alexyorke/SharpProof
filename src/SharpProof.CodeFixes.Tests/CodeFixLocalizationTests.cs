using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.TestSupport;

namespace SharpProof.CodeFixes.Test;

[TestFixture]
public sealed class CodeFixLocalizationTests
{
    [Test]
    public void CodeFixResourcesAreLocalizedForAllVisualStudioLocales()
    {
        LocalizationAssertions.AssertResourceTableLocalized(
            CodeFixResources.ResourceManager,
            typeof(CodeFixResources));
    }

    [Test]
    public void CodeFixResourceHelperRejectsNullKey()
    {
        Assert.Throws<ArgumentNullException>((Action)(() => CodeFixResources.GetString(null!)));
    }

    [Test]
    [NonParallelizable]
    public async Task CodeActionTitleLocalizesWhileEquivalenceKeyRemainsCultureInvariant()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample
            {
                public static int Step(int x)
                {
                    Contract.Requires(x >= 0);
                    var y = x + 1;
                    Contract.Ensures(Contract.Result<int>() > x);
                    return y;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Sample", LanguageNames.CSharp)
            .WithMetadataReferences(TestMetadataReferences.WithSharpProof)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var document = project.AddDocument("Sample.cs", SourceText.From(source));
        var compilation = (await document.Project.GetCompilationAsync(TestContext.CurrentContext.CancellationToken))!;
        var diagnostics = await compilation.WithAnalyzers([new SharpProofAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.CurrentContext.CancellationToken);
        var late = diagnostics.Single(static d => d.Id == "SP0024");

        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de");
            var fixes = new List<CodeAction>();
            await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
                new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken));
            Assert.That(fixes, Has.Count.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fixes[0].Title, Is.Not.Empty.And.Not.EqualTo("Move contract clause to method prologue"));
                Assert.That(fixes[0].EquivalenceKey, Is.EqualTo("SharpProof.MoveClauseToPrologue"));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
