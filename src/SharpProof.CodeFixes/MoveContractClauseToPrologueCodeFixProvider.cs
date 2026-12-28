using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace SharpProof.CodeFixes;

/// <summary>Moves a misplaced contract clause into the contiguous method prologue when safe.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MoveContractClauseToPrologueCodeFixProvider)), Shared]
public sealed class MoveContractClauseToPrologueCodeFixProvider : CodeFixProvider
{
    private const string EquivalenceKey = "SharpProof.MoveClauseToPrologue";

    public override ImmutableArray<string> FixableDiagnosticIds => ["SP0024"];

    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document ?? throw new ArgumentException("A code-fix document is required.", nameof(context));
        var root = (await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
        var model = (await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;

        foreach (var diagnostic in context.Diagnostics)
        {
            if (!diagnostic.Properties.TryGetValue("SharpProof.FixKind", out var fixKind) || fixKind != "MoveClauseToPrologue")
            {
                continue;
            }

            var statement = root.FindNode(diagnostic.Location.SourceSpan).FirstAncestorOrSelf<ExpressionStatementSyntax>();
            if (statement == null || statement.Parent is not BlockSyntax block || block.Parent is not BaseMethodDeclarationSyntax ||
                statement.ContainsDirectives)
            {
                continue;
            }

            var dataFlow = model.AnalyzeDataFlow(statement);
            if (dataFlow == null || !dataFlow.Succeeded || dataFlow.ReadInside.Any(static symbol => symbol is ILocalSymbol))
            {
                continue;
            }

            var statementIndex = block.Statements.IndexOf(statement);
            var insertIndex = 0;
            while (insertIndex < statementIndex && IsContractClauseStatement(block.Statements[insertIndex], model, context.CancellationToken))
            {
                insertIndex++;
            }

            // An opening #if often belongs to the first statement we cross.
            if (insertIndex >= statementIndex ||
                block.Statements.Skip(insertIndex).Take(statementIndex - insertIndex).Any(static item => item.ContainsDirectives))
            {
                continue;
            }

            var reordered = block.Statements.RemoveAt(statementIndex).Insert(insertIndex, statement.WithAdditionalAnnotations(Formatter.Annotation));
            var updatedBlock = block.WithStatements(reordered);
            var changedDocument = document.WithSyntaxRoot(root.ReplaceNode(block, updatedBlock));
            if (await CodeFixCompilationValidation.HasNewErrorsAsync(document.Project, changedDocument.Project, context.CancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            context.RegisterCodeFix(
                CodeAction.Create(
                    CodeFixResources.GetString(nameof(CodeFixResources.MoveClauseToPrologue_Title)),
                    _ => Task.FromResult(changedDocument),
                    EquivalenceKey),
                diagnostic);
        }
    }

    internal static bool IsContractClauseStatement(StatementSyntax statement, SemanticModel model, CancellationToken cancellationToken)
    {
        statement = statement ?? throw new ArgumentNullException(nameof(statement));
        model = model ?? throw new ArgumentNullException(nameof(model));
        if (statement is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation })
        {
            return false;
        }

        return model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method &&
            method.IsStatic &&
            method.Name is "Requires" or "Ensures" or "Assume" &&
            method.ContainingAssembly.Identity.Name == "SharpProof.Attributes" &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, model.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract"));
    }
}
