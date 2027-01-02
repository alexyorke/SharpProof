using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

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
            if (item is EmptyStatementSyntax)
            {
                continue;
            }

            if (item is not (LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: 0, UsingKeyword.RawKind: 0 } or ExpressionStatementSyntax))
            {
                return false;
            }

            var operation = model.GetOperation(item, cancellationToken);
            if (operation == null || !operation.DescendantsAndSelf().All(IsSafeOperation))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeOperation(IOperation operation)
    {
        return operation switch
        {
            IExpressionStatementOperation => true,
            IVariableDeclarationGroupOperation => true,
            IVariableDeclarationOperation => true,
            IVariableDeclaratorOperation => true,
            IVariableInitializerOperation => true,
            ILiteralOperation => true,
            IDefaultValueOperation => true,
            INameOfOperation => true,
            ITypeOfOperation => true,
            ISizeOfOperation => true,
            IFieldReferenceOperation field => field.ConstantValue.HasValue,
            ILocalReferenceOperation local => !local.Local.IsRef,
            IParameterReferenceOperation => true,
            IParenthesizedOperation => true,
            IConditionalOperation => true,
            ICoalesceOperation => true,
            ITupleOperation => true,
            ISimpleAssignmentOperation assignment =>
                !assignment.IsRef &&
                assignment.Target is ILocalReferenceOperation { Local.IsRef: false },
            ICompoundAssignmentOperation compound =>
                compound.Target is ILocalReferenceOperation { Local.IsRef: false } &&
                !compound.IsChecked &&
                compound.OperatorMethod == null &&
                compound.OperatorKind is not (BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder or BinaryOperatorKind.None) &&
                compound.Type?.SpecialType is not (SpecialType.System_String or SpecialType.System_Decimal),
            IIncrementOrDecrementOperation incDec =>
                incDec.Target is ILocalReferenceOperation { Local.IsRef: false } &&
                !incDec.IsChecked &&
                incDec.OperatorMethod == null &&
                incDec.Type?.SpecialType != SpecialType.System_Decimal,
            IBinaryOperation binary =>
                !binary.IsChecked &&
                binary.OperatorMethod == null &&
                binary.OperatorKind is not (BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder or BinaryOperatorKind.None) &&
                binary.Type?.SpecialType is not (SpecialType.System_String or SpecialType.System_Decimal),
            IUnaryOperation unary =>
                !unary.IsChecked &&
                unary.OperatorMethod == null &&
                unary.OperatorKind is UnaryOperatorKind.Plus or UnaryOperatorKind.Minus or UnaryOperatorKind.Not or UnaryOperatorKind.BitwiseNegation &&
                unary.Type?.SpecialType != SpecialType.System_Decimal,
            IConversionOperation conversion =>
                conversion.IsImplicit &&
                !conversion.IsChecked &&
                !conversion.IsTryCast &&
                conversion.OperatorMethod == null,
            _ => false,
        };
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
