using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.CodeFixes;

namespace SharpProof.DeveloperExperience.Test;

[TestFixture]
public sealed class CodeFixValidationTests
{
    private const string Broken = "class C { void M() { int x = \"a\"; } }";

    [TestCase("class C { /* moved */ void M() { int x = \"a\"; } }", false)]
    [TestCase("class C { void M() { int x = \"bc\"; } }", true)]
    public async Task AnErrorIsTheSameOnlyWhileItsTextIs(string changed, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(changed);

        using var workspace = new AdhocWorkspace();
        var document = workspace
            .AddProject("Fixes", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument("C.cs", SourceText.From(Broken));

        var result = await CodeFixCompilationValidation.HasNewErrorsAsync(
            document.Project,
            document.WithText(SourceText.From(changed)).Project,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result, Is.EqualTo(isNew));
    }
}
