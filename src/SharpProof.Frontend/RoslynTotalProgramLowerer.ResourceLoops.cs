using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private OperationId ResourceLoopSite(IOperation condition, OperationId fallback)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        RepositoryParameterGuard.ThrowIfInvalid(fallback.IsDefault, nameof(fallback));
        if (_calls?.CaptureResourceLoopEntries != true || condition.Language != LanguageNames.CSharp ||
            condition is not IBinaryOperation
            {
                OperatorMethod: null, LeftOperand: ILocalReferenceOperation,
                OperatorKind: BinaryOperatorKind.LessThan or BinaryOperatorKind.GreaterThan
            })
        { return fallback; }
        var syntax = condition.Syntax;
        while (syntax.Parent is ParenthesizedExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalOrExpression })
        { syntax = syntax.Parent; }
        var guard = syntax.Parent switch
        {
            ForStatementSyntax loop => loop.Condition,
            WhileStatementSyntax loop => loop.Condition,
            _ => null
        };
        if (guard?.Span != syntax.Span)
        { return fallback; }
        return _context.Factory.CreateOperation(IrSourceLoopEntry.GuardMarker, _context.Factory.GetOperationInfo(fallback).SourceSpan);
    }
}
