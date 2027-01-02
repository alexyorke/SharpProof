using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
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

            if (insertIndex >= statementIndex)
            {
                continue;
            }

            var skipped = block.Statements.Skip(insertIndex).Take(statementIndex - insertIndex).ToList();
            if (skipped.Any(static item => item.ContainsDirectives) ||
                !CanMoveAcross(skipped, dataFlow, model, context.CancellationToken))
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

    private static bool CanMoveAcross(
        List<StatementSyntax> skipped,
        DataFlowAnalysis clauseFlow,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        var skippedFlow = model.AnalyzeDataFlow(skipped[0], skipped[skipped.Count - 1]);
        if (skippedFlow == null || !skippedFlow.Succeeded)
        {
            return false;
        }

        var written = skippedFlow.WrittenInside;
        if (clauseFlow.ReadInside.Any(symbol => written.Contains(symbol, SymbolEqualityComparer.Default)))
        {
            return false;
        }

        foreach (var item in skipped)
        {
            if (item is not (LocalDeclarationStatementSyntax or ExpressionStatementSyntax or EmptyStatementSyntax))
            {
                return false;
            }

            foreach (var node in item.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case ThrowExpressionSyntax:
                    case AwaitExpressionSyntax:
                    case InvocationExpressionSyntax:
                    case ObjectCreationExpressionSyntax:
                    case ImplicitObjectCreationExpressionSyntax:
                        return false;
                    case AssignmentExpressionSyntax assignment
                        when model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol is not ILocalSymbol { IsRef: false }:
                        return false;
                    case PrefixUnaryExpressionSyntax prefix
                        when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression &&
                             model.GetSymbolInfo(prefix.Operand, cancellationToken).Symbol is not ILocalSymbol { IsRef: false }:
                        return false;
                    case PostfixUnaryExpressionSyntax postfix
                        when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression &&
                             model.GetSymbolInfo(postfix.Operand, cancellationToken).Symbol is not ILocalSymbol { IsRef: false }:
                        return false;
                }
            }
        }

        return true;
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
