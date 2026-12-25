using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace SharpProof.CodeFixes;

/// <summary>Mirrors a runtime argument guard as a static Contract.Requires clause while preserving the guard.</summary>
[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(MirrorGuardAsRequiresRefactoringProvider)), Shared]
public sealed class MirrorGuardAsRequiresRefactoringProvider : CodeRefactoringProvider
{
    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        var compilationUnit = (CompilationUnitSyntax)(await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
        var statement = compilationUnit.FindNode(context.Span).FirstAncestorOrSelf<StatementSyntax>();
        if (statement == null || statement.Parent is not BlockSyntax block || block.Parent is not BaseMethodDeclarationSyntax)
        {
            return;
        }

        var model = (await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;
        if (model.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")?.ContainingAssembly.Name != "SharpProof.Attributes")
        {
            return;
        }

        var condition = TryExtractRequiresCondition(statement, model, context.CancellationToken);
        if (condition == null)
        {
            return;
        }

        var requiresStatement = ContractPrologueRefactoringProvider.CreateContractCallStatement("Requires", condition);
        var insertIndex = 0;
        while (insertIndex < block.Statements.Count &&
               MoveContractClauseToPrologueCodeFixProvider.IsContractClauseStatement(block.Statements[insertIndex], model, context.CancellationToken))
        {
            insertIndex++;
        }

        var updatedBlock = block.WithStatements(block.Statements.Insert(insertIndex, requiresStatement));
        var updatedRoot = ContractPrologueRefactoringProvider.EnsureSharpProofUsing(compilationUnit.ReplaceNode(block, updatedBlock));
        var changedDocument = context.Document.WithSyntaxRoot(updatedRoot);
        if (await CodeFixCompilationValidation.HasNewErrorsAsync(context.Document.Project, changedDocument.Project, context.CancellationToken).ConfigureAwait(false))
        {
            return;
        }

        context.RegisterRefactoring(CodeAction.Create(
            "Mirror runtime guard as Contract.Requires",
            async cancellationToken => await Formatter.FormatAsync(changedDocument, cancellationToken: cancellationToken).ConfigureAwait(false),
            nameof(MirrorGuardAsRequiresRefactoringProvider)));
    }

    internal static ExpressionSyntax? TryExtractRequiresCondition(StatementSyntax statement, SemanticModel model, CancellationToken cancellationToken)
    {
        statement = statement ?? throw new ArgumentNullException(nameof(statement));
        model = model ?? throw new ArgumentNullException(nameof(model));

        if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation } &&
            invocation.ArgumentList.Arguments.Count >= 1 &&
            model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method &&
            method.IsStatic &&
            method.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
        {
            var firstArg = invocation.ArgumentList.Arguments[0].Expression;
            if (model.GetSymbolInfo(firstArg, cancellationToken).Symbol is not IParameterSymbol)
            {
                return null;
            }

            var cleanArg = firstArg.WithoutTrivia();
            return (method.ContainingType.Name, method.Name) switch
            {
                ("ArgumentNullException", "ThrowIfNull") =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.NotEqualsExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)),
                ("ArgumentOutOfRangeException", "ThrowIfNegative") =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                ("ArgumentOutOfRangeException", "ThrowIfNegativeOrZero") =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                _ => null
            };
        }

        if (statement is IfStatementSyntax { Else: null } ifStatement && IsThrowOnly(ifStatement.Statement))
        {
            var dataFlow = model.AnalyzeDataFlow(ifStatement.Condition);
            if (dataFlow == null || !dataFlow.Succeeded || dataFlow.ReadInside.Any(static symbol => symbol is not IParameterSymbol))
            {
                return null;
            }

            return NegateCondition(ifStatement.Condition);
        }

        return null;
    }

    private static bool IsThrowOnly(StatementSyntax statement)
    {
        return statement is ThrowStatementSyntax ||
            (statement is BlockSyntax block && block.Statements.Count == 1 && block.Statements[0] is ThrowStatementSyntax);
    }

    private static ExpressionSyntax NegateCondition(ExpressionSyntax condition)
    {
        if (condition is BinaryExpressionSyntax binary)
        {
            var negatedKind = binary.Kind() switch
            {
                SyntaxKind.LessThanExpression => SyntaxKind.GreaterThanOrEqualExpression,
                SyntaxKind.LessThanOrEqualExpression => SyntaxKind.GreaterThanExpression,
                SyntaxKind.GreaterThanExpression => SyntaxKind.LessThanOrEqualExpression,
                SyntaxKind.GreaterThanOrEqualExpression => SyntaxKind.LessThanExpression,
                SyntaxKind.EqualsExpression => SyntaxKind.NotEqualsExpression,
                SyntaxKind.NotEqualsExpression => SyntaxKind.EqualsExpression,
                _ => SyntaxKind.None
            };
            if (negatedKind != SyntaxKind.None)
            {
                return SyntaxFactory.BinaryExpression(negatedKind, binary.Left.WithoutTrivia(), binary.Right.WithoutTrivia());
            }
        }

        return SyntaxFactory.PrefixUnaryExpression(
            SyntaxKind.LogicalNotExpression,
            SyntaxFactory.ParenthesizedExpression(condition.WithoutTrivia()));
    }
}
