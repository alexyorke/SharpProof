using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.CodeFixes;

namespace SharpProof.CodeFixes.Test;

[TestFixture]
public sealed class IdeEditingResilienceTests
{
    private static readonly ImmutableArray<(string Name, string Source)> BrokenSources =
    [
        (
            "HalfTypedMethod",
            """
            using SharpProof.Attributes;
            public static class HalfTyped
            {
                public static int Compute(int x)
                {
                    Contract.Requires(x >
            """
        ),
        (
            "MissingBracesAndSemicolons",
            """
            using SharpProof.Attributes;
            public class MissingDelimiters
            {
                public int Run(int x)
                {
                    if (x < 0) throw new ArgumentOutOfRangeException(nameof(x))
                    Contract.Ensures(Contract.Result<string>() ==
                    return x
            """
        ),
        (
            "BrokenAttributesAndCompanion",
            """
            using SharpProof.Attributes;
            public interface IBroken
            {
                int Step(int x);
            }
            [ContractFor(typeof(IBroken
            public static class BrokenContracts
            {
                [EnforcePure(
                public static int Step(IBroken self, int
            """
        ),
        (
            "UnresolvedTypes",
            """
            public static class Unresolved
            {
                public static MissingType Call(UnknownInput input)
                {
                    if (input == null) throw new MissingException();
                    Contract.Ensures(Contract.Result<OtherMissing>() != null);
                    return default;
                }
            }
            """
        ),
        (
            "IncompleteContractCalls",
            """
            using SharpProof.Attributes;
            public static class Incomplete
            {
                public static int M(int x)
                {
                    var y = x + 1;
                    Contract.Requires(
                    Contract.Ensures(Contract.Result<
                    return y;
                }
            }
            """
        ),
        ("EmptyDocument", string.Empty),
    ];

    private static readonly ImmutableArray<CodeFixProvider> AllCodeFixProviders =
    [
        new ResultTypeCodeFixProvider(),
        new MoveContractClauseToPrologueCodeFixProvider(),
        new GenerateCompanionCodeFixProvider(),
        new MissingCompanionMemberCodeFixProvider(),
    ];

    private static readonly ImmutableArray<CodeRefactoringProvider> AllRefactoringProviders =
    [
        new CompanionRefactoringProvider(),
        new ContractPrologueRefactoringProvider(),
        new MirrorGuardAsRequiresRefactoringProvider(),
    ];

    [Test]
    public async Task AllCodeFixProvidersSurviveBrokenSyntaxTreesWithoutUnhandledExceptions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        foreach (var (name, source) in BrokenSources)
        {
            using var workspace = new AdhocWorkspace();
            var document = CreateDocument(workspace, name + ".cs", source);
            var tree = (await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false))!;
            var span = source.Length > 0 ? new TextSpan(0, Math.Min(source.Length, 10)) : new TextSpan(0, 0);
            var location = Location.Create(tree, span);

            foreach (var provider in AllCodeFixProviders)
            {
                foreach (var diagnosticId in provider.FixableDiagnosticIds)
                {
                    var descriptor = new DiagnosticDescriptor(
                        diagnosticId,
                        "Test",
                        "Test",
                        "Usage",
                        DiagnosticSeverity.Error,
                        isEnabledByDefault: true
                    );
                    var diagnostic = Diagnostic.Create(descriptor, location);
                    var actions = new List<CodeAction>();

                    await provider
                        .RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), ct))
                        .ConfigureAwait(false);
                }
            }
        }
    }

    [Test]
    public async Task AllCodeRefactoringProvidersSurviveBrokenSyntaxTreesWithoutUnhandledExceptions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        foreach (var (name, source) in BrokenSources)
        {
            using var workspace = new AdhocWorkspace();
            var document = CreateDocument(workspace, name + ".cs", source);
            var root = (await document.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var spans = ImmutableArray.CreateBuilder<TextSpan>();
            spans.Add(new TextSpan(0, 0));
            foreach (var token in root.DescendantTokens().Take(12))
            {
                spans.Add(token.Span);
            }

            foreach (var provider in AllRefactoringProviders)
            {
                foreach (var span in spans.ToImmutable())
                {
                    var actions = new List<CodeAction>();
                    await provider
                        .ComputeRefactoringsAsync(new CodeRefactoringContext(document, span, actions.Add, ct))
                        .ConfigureAwait(false);
                }
            }
        }
    }

    [Test]
    public async Task AllCodeFixAndRefactoringProvidersHandlePreCancelledTokensCleanly()
    {
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);

        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, "Canceled.cs", BrokenSources[1].Source);
        var tree = (await document.GetSyntaxTreeAsync(TestContext.CurrentContext.CancellationToken).ConfigureAwait(false))!;
        var span = new TextSpan(0, Math.Min(BrokenSources[1].Source.Length, 10));
        var location = Location.Create(tree, span);

        foreach (var provider in AllCodeFixProviders)
        {
            var descriptor = new DiagnosticDescriptor(
                provider.FixableDiagnosticIds[0],
                "Test",
                "Test",
                "Usage",
                DiagnosticSeverity.Error,
                isEnabledByDefault: true
            );
            var diagnostic = Diagnostic.Create(descriptor, location);
            try
            {
                await provider
                    .RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (_, _) => { }, canceled.Token))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Standard cancellation path.
            }
        }

        foreach (var provider in AllRefactoringProviders)
        {
            try
            {
                await provider
                    .ComputeRefactoringsAsync(new CodeRefactoringContext(document, span, _ => { }, canceled.Token))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Standard cancellation path.
            }
        }
    }

    private static Document CreateDocument(AdhocWorkspace workspace, string name, string source)
    {
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace
            .CurrentSolution.AddProject(projectId, "IdeResilienceCodeFixProject", "IdeResilienceCodeFixProject", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(projectId, TestMetadataReferences.WithSharpProof)
            .AddDocument(documentId, name, SourceText.From(source));
        return solution.GetDocument(documentId)!;
    }
}
