using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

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

        var marker = new SyntaxAnnotation();
        var requiresStatement = ContractPrologueRefactoringProvider.CreateContractCallStatement("Requires", condition)
            .WithAdditionalAnnotations(marker);
        var insertIndex = 0;
        while (insertIndex < block.Statements.Count &&
               MoveContractClauseToPrologueCodeFixProvider.IsContractClauseStatement(block.Statements[insertIndex], model, context.CancellationToken))
        {
            insertIndex++;
        }

        // An intervening statement can change a parameter or return without
        // reaching this guard. Only cross other entry guards.
        var guardIndex = block.Statements.IndexOf(statement);
        for (var index = insertIndex; index < guardIndex; index++)
        {
            var prior = block.Statements[index];
            if (TryExtractRequiresCondition(prior, model, context.CancellationToken) == null)
            { return; }
        }

        var updatedBlock = block.WithStatements(block.Statements.Insert(insertIndex, requiresStatement));
        var updatedRoot = ContractPrologueRefactoringProvider.EnsureSharpProofUsing(compilationUnit.ReplaceNode(block, updatedBlock));
        var changedDocument = context.Document.WithSyntaxRoot(updatedRoot);
        if (!await ContractPrologueRefactoringProvider.BindsContractClausesAsync(context.Document.Project, changedDocument, marker, context.CancellationToken).ConfigureAwait(false))
        {
            return;
        }

        context.RegisterRefactoring(CodeAction.Create(
            CodeFixResources.GetString(nameof(CodeFixResources.MirrorGuardAsRequires_Title)),
            async cancellationToken => await Formatter.FormatAsync(changedDocument, cancellationToken: cancellationToken).ConfigureAwait(false),
            nameof(MirrorGuardAsRequiresRefactoringProvider)));
    }

    internal static ExpressionSyntax? TryExtractRequiresCondition(StatementSyntax statement, SemanticModel model, CancellationToken cancellationToken)
    {
        statement = statement ?? throw new ArgumentNullException(nameof(statement));
        model = model ?? throw new ArgumentNullException(nameof(model));

        // Mirroring across a conditional directive can make a guard unconditional.
        if (statement.ContainsDirectives)
        { return null; }

        if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation } &&
            model.GetOperation(invocation, cancellationToken) is IInvocationOperation { TargetMethod: { IsStatic: true } method } call &&
            method.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true } &&
            SymbolEqualityComparer.Default.Equals(method.ContainingAssembly,
                model.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly))
        {
            // A named paramName can run before the value is read and mutate
            // the storage of a ref parameter through an alias.
            var guarded = call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 0);
            if (guarded?.Syntax is not ArgumentSyntax argument ||
                model.GetSymbolInfo(argument.Expression, cancellationToken).Symbol is not IParameterSymbol parameter ||
                !CanRepeatGuard(call.Descendants(), method.ContainingAssembly) ||
                model.AnalyzeDataFlow(invocation) is not { Succeeded: true, WrittenInside.IsEmpty: true })
            {
                return null;
            }

            var cleanArg = argument.Expression.WithoutTrivia();
            var secondArg = TryGetSecondaryGuardOperand(call, model, cancellationToken);
            return (method.ContainingType.Name, method.Name) switch
            {
                // ThrowIfNull tests identity even when the parameter overloads !=.
                ("ArgumentNullException", "ThrowIfNull") when parameter.Type.SpecialType != SpecialType.System_String &&
                    model.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp9 } =>
                    SyntaxFactory.IsPatternExpression(cleanArg, SyntaxFactory.UnaryPattern(
                        SyntaxFactory.ConstantPattern(SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)))),
                ("ArgumentNullException", "ThrowIfNull") =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.NotEqualsExpression,
                        parameter.Type.SpecialType == SpecialType.System_String ? cleanArg :
                            SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)), cleanArg),
                        SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)),
                // IsNegative distinguishes signed zero. Both decimal zeros
                // fail the strictly positive guard, and decimal has no NaN.
                ("ArgumentOutOfRangeException", "ThrowIfNegative") when IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                ("ArgumentOutOfRangeException", "ThrowIfNegativeOrZero") when
                    parameter.Type.SpecialType == SpecialType.System_Decimal || IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                ("ArgumentOutOfRangeException", "ThrowIfZero") when IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.NotEqualsExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                ("ArgumentOutOfRangeException", "ThrowIfLessThan") when secondArg != null && IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression, cleanArg, secondArg),
                ("ArgumentOutOfRangeException", "ThrowIfLessThanOrEqual") when secondArg != null && IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanExpression, cleanArg, secondArg),
                ("ArgumentOutOfRangeException", "ThrowIfGreaterThan") when secondArg != null && IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.LessThanOrEqualExpression, cleanArg, secondArg),
                ("ArgumentOutOfRangeException", "ThrowIfGreaterThanOrEqual") when secondArg != null && IsIntegral(parameter.Type, method.ContainingAssembly) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.LessThanExpression, cleanArg, secondArg),
                ("ArgumentOutOfRangeException", "ThrowIfEqual") when secondArg != null && (IsIntegral(parameter.Type, method.ContainingAssembly) || parameter.Type.SpecialType == SpecialType.System_Boolean) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.NotEqualsExpression, cleanArg, secondArg),
                ("ArgumentOutOfRangeException", "ThrowIfNotEqual") when secondArg != null && (IsIntegral(parameter.Type, method.ContainingAssembly) || parameter.Type.SpecialType == SpecialType.System_Boolean) =>
                    SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, cleanArg, secondArg),
                ("ArgumentException", "ThrowIfNullOrEmpty") when parameter.Type.SpecialType == SpecialType.System_String =>
                    SyntaxFactory.BinaryExpression(
                        SyntaxKind.LogicalAndExpression,
                        SyntaxFactory.BinaryExpression(SyntaxKind.NotEqualsExpression, cleanArg, SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)),
                        SyntaxFactory.BinaryExpression(
                            SyntaxKind.GreaterThanExpression,
                            SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, cleanArg, SyntaxFactory.IdentifierName("Length")),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0)))),
                ("ObjectDisposedException", "ThrowIf") when parameter.Type.SpecialType == SpecialType.System_Boolean =>
                    SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, cleanArg),
                _ => null
            };
        }

        if (statement is IfStatementSyntax { Else: null } ifStatement && IsThrowOnly(ifStatement.Statement))
        {
            var dataFlow = model.AnalyzeDataFlow(ifStatement.Condition);
            if (dataFlow == null || !dataFlow.Succeeded || !dataFlow.WrittenInside.IsEmpty ||
                dataFlow.ReadInside.Any(static symbol => symbol is not IParameterSymbol))
            {
                return null;
            }

            // Negating a truthy value could bind a user-defined ! instead of
            // negating the Boolean that the original condition tested.
            if (model.GetTypeInfo(ifStatement.Condition, cancellationToken).Type?.SpecialType != SpecialType.System_Boolean ||
                model.GetOperation(ifStatement, cancellationToken) is not IConditionalOperation conditional ||
                !CanRepeatGuard(conditional.Condition.DescendantsAndSelf(),
                    model.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly))
            { return null; }

            return NegateCondition(ifStatement.Condition, model, cancellationToken);
        }

        return null;
    }

    // Apply the same rule to the selected guard and the guards it crosses.
    // Data flow alone cannot see writes made by an indexer, operator or helper.
    private static bool CanRepeatGuard(IEnumerable<IOperation> parts, IAssemblySymbol core)
    {
        return parts.All(part => part.Type?.TypeKind != TypeKind.Dynamic &&
            (part is IParameterReferenceOperation or ILiteralOperation or IArgumentOperation or
                IFieldReferenceOperation { Field.IsConst: true } or IArrayElementReferenceOperation or
                IParenthesizedOperation or IDefaultValueOperation or INameOfOperation or ITypeOfOperation or
                IConditionalOperation { ConstantValue.HasValue: true } or
                // Interface tests and casts can invoke IDynamicInterfaceCastable.
                IIsTypeOperation { TypeOperand.TypeKind: not (TypeKind.Interface or TypeKind.TypeParameter) } or
                ITypePatternOperation { MatchedType.TypeKind: not (TypeKind.Interface or TypeKind.TypeParameter) } or
                IIsPatternOperation or IConstantPatternOperation or
                INegatedPatternOperation or IBinaryPatternOperation or IRelationalPatternOperation or
                // Even built-in string concatenation can invoke an object's ToString.
                IBinaryOperation { OperatorMethod: null, Type.SpecialType: not SpecialType.System_String } or
                IUnaryOperation { OperatorMethod: null } or
                IConversionOperation { OperatorMethod: null, Type.TypeKind: not (TypeKind.Interface or TypeKind.TypeParameter) } ||
             part is IBinaryOperation { OperatorMethod.ContainingType: { } type } && IsFrameworkNumber(type) ||
             part is IPropertyReferenceOperation { Property: { IsStatic: true, Name: "Zero", ContainingType: { } owner } } &&
                IsFrameworkNumber(owner)));

        bool IsFrameworkNumber(INamedTypeSymbol type)
        {
            return type.SpecialType == SpecialType.System_Decimal || IsIntegral(type, core) ||
                type.Name == "Half" && SymbolEqualityComparer.Default.Equals(type, core.GetTypeByMetadataName("System.Half"));
        }
    }

    private static ExpressionSyntax? TryGetSecondaryGuardOperand(
        IInvocationOperation call,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        // Generic numeric guards may round both arguments before comparing.
        // A direct integral comparison would describe a different constraint.
        if (call.TargetMethod.Parameters.Length != 3 ||
            call.TargetMethod.Parameters[0].Type.SpecialType is SpecialType.System_Single or SpecialType.System_Double ||
            call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 1) is not { Syntax: ArgumentSyntax argument } ||
            (!model.GetConstantValue(argument.Expression, cancellationToken).HasValue &&
             model.GetSymbolInfo(argument.Expression, cancellationToken).Symbol is not IParameterSymbol))
        { return null; }

        var operand = argument.Expression.WithoutTrivia();
        // A binary or conditional constant can bind less tightly than the
        // generated comparison when the formatted document is parsed again.
        return operand is BinaryExpressionSyntax or ConditionalExpressionSyntax or IsPatternExpressionSyntax
            ? SyntaxFactory.ParenthesizedExpression(operand)
            : operand;
    }

    private static bool IsThrowOnly(StatementSyntax statement)
    {
        return statement is ThrowStatementSyntax ||
            (statement is BlockSyntax block && block.Statements.Count == 1 && block.Statements[0] is ThrowStatementSyntax);
    }

    private static bool IsIntegral(ITypeSymbol type, IAssemblySymbol core)
    {
        return type.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
            SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or
            SpecialType.System_Char ||
            type.Name is "Int128" or "UInt128" &&
            SymbolEqualityComparer.Default.Equals(type, core.GetTypeByMetadataName("System." + type.Name));
    }

    private static ExpressionSyntax NegateCondition(ExpressionSyntax condition, SemanticModel model, CancellationToken cancellationToken)
    {
        // Opposite relational operators can both be false for null or NaN.
        // Check the promoted operand type and never assume overloaded operators are complements.
        if (condition is BinaryExpressionSyntax binary &&
            model.GetOperation(binary, cancellationToken) is IBinaryOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_Boolean } operation &&
            (operation.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals ||
             (!operation.IsLifted && operation.LeftOperand.Type?.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double))))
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
