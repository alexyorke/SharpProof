using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;

namespace SharpProof.CodeFixes;

/// <summary>Scaffolds a starter SharpProof contract prologue on a method.</summary>
[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(ContractPrologueRefactoringProvider)), Shared]
public sealed class ContractPrologueRefactoringProvider : CodeRefactoringProvider
{
    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        var compilationUnit = (CompilationUnitSyntax)(await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
        var method = compilationUnit.FindNode(context.Span).FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method?.Body == null || !method.Identifier.Span.IntersectsWith(context.Span))
        {
            return;
        }

        var model = (await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;
        if (model.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")?.ContainingAssembly.Name != "SharpProof.Attributes" ||
            model.GetDeclaredSymbol(method, context.CancellationToken) is not IMethodSymbol symbol)
        {
            return;
        }

        if (method.Body.Statements.Count > 0 &&
            MoveContractClauseToPrologueCodeFixProvider.IsContractClauseStatement(method.Body.Statements[0], model, context.CancellationToken))
        {
            return;
        }

        var statements = new List<StatementSyntax>
        {
            CreateContractCallStatement("Requires", SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression))
        };
        if (!symbol.ReturnsVoid && !symbol.IsAsync && IsSimpleEqualityReturnType(symbol.ReturnType))
        {
            var returnType = (TypeSyntax)SyntaxGenerator.GetGenerator(context.Document)
                .TypeExpression(symbol.ReturnType)
                .WithAdditionalAnnotations(Simplifier.Annotation);
            var resultCall = CreateContractResultExpression(returnType);
            var equality = SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, resultCall, resultCall);
            statements.Add(CreateContractCallStatement("Ensures", equality));
        }
        else if (!symbol.ReturnsVoid && !symbol.IsAsync)
        {
            statements.Add(CreateContractCallStatement("Ensures", SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression)));
        }

        var marker = new SyntaxAnnotation();
        var updatedBody = method.Body.WithStatements(method.Body.Statements.InsertRange(0,
            statements.Select(statement => statement.WithAdditionalAnnotations(marker))));
        var updatedRoot = EnsureSharpProofUsing(compilationUnit.ReplaceNode(method.Body, updatedBody));
        var changedDocument = context.Document.WithSyntaxRoot(updatedRoot);
        if (!await BindsContractClausesAsync(context.Document.Project, changedDocument, marker, context.CancellationToken).ConfigureAwait(false))
        {
            return;
        }

        context.RegisterRefactoring(CodeAction.Create(
            CodeFixResources.GetString(nameof(CodeFixResources.AddContractPrologue_Title)),
            async cancellationToken =>
            {
                var simplified = await Simplifier.ReduceAsync(changedDocument, cancellationToken: cancellationToken).ConfigureAwait(false);
                return await Formatter.FormatAsync(simplified, cancellationToken: cancellationToken).ConfigureAwait(false);
            },
            nameof(ContractPrologueRefactoringProvider)));
    }

    internal static async Task<bool> BindsContractClausesAsync(Project original, Document changedDocument, SyntaxAnnotation marker, CancellationToken cancellationToken)
    {
        original = original ?? throw new ArgumentNullException(nameof(original));
        changedDocument = changedDocument ?? throw new ArgumentNullException(nameof(changedDocument));
        marker = marker ?? throw new ArgumentNullException(nameof(marker));
        if (await CodeFixCompilationValidation.HasNewErrorsAsync(original, changedDocument.Project, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var model = (await changedDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
        var root = await model.SyntaxTree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is CompilationUnitSyntax unit && unit.Usings.Any(static directive =>
            directive.ContainsDirectives && directive.DescendantTrivia().Any(static trivia =>
                trivia.IsKind(SyntaxKind.IfDirectiveTrivia) || trivia.IsKind(SyntaxKind.ElifDirectiveTrivia) ||
                trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))))
        { return false; }
        return root.GetAnnotatedNodes(marker).Cast<StatementSyntax>().All(statement =>
            MoveContractClauseToPrologueCodeFixProvider.IsContractClauseStatement(statement, model, cancellationToken));
    }

    internal static StatementSyntax CreateContractCallStatement(string methodName, ExpressionSyntax argument)
    {
        methodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
        argument = argument ?? throw new ArgumentNullException(nameof(argument));
        var memberAccess = SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            SyntaxFactory.IdentifierName("Contract"),
            SyntaxFactory.IdentifierName(methodName));
        var invocation = SyntaxFactory.InvocationExpression(
            memberAccess,
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(argument))));
        return SyntaxFactory.ExpressionStatement(invocation).WithAdditionalAnnotations(Formatter.Annotation);
    }

    internal static ExpressionSyntax CreateNonNullCondition(ExpressionSyntax operand, ITypeSymbol type, SemanticModel model)
    {
        return type.SpecialType == SpecialType.System_String ||
            model.SyntaxTree.Options is not CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp9 }
            ? SyntaxFactory.BinaryExpression(
                SyntaxKind.NotEqualsExpression,
                type.SpecialType is SpecialType.System_String or SpecialType.System_Object ? operand :
                    SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)), operand),
                SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))
            : SyntaxFactory.IsPatternExpression(
                operand,
                SyntaxFactory.UnaryPattern(
                    SyntaxFactory.ConstantPattern(
                        SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    internal static CompilationUnitSyntax EnsureSharpProofUsing(CompilationUnitSyntax root)
    {
        root = root ?? throw new ArgumentNullException(nameof(root));
        if (root.Usings.Any(static directive => directive.Name?.ToString() == "SharpProof.Attributes"))
        {
            return root;
        }

        var usingDirective = SyntaxFactory.UsingDirective(
            SyntaxFactory.QualifiedName(
                SyntaxFactory.IdentifierName("SharpProof"),
                SyntaxFactory.IdentifierName("Attributes")))
            .WithTrailingTrivia(SyntaxFactory.LineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation);
        if (root.Usings.Count == 0 && root.Externs.Count == 0)
        {
            var leading = root.GetLeadingTrivia();
            var lastSymbol = leading.LastOrDefault(static trivia =>
                trivia.IsKind(SyntaxKind.DefineDirectiveTrivia) || trivia.IsKind(SyntaxKind.UndefDirectiveTrivia));
            if (lastSymbol != default)
            {
                var split = leading.IndexOf(lastSymbol) + 1;
                usingDirective = usingDirective.WithLeadingTrivia(leading.Take(split));
                root = root.WithLeadingTrivia(leading.Skip(split));
            }
        }
        return root.AddUsings(usingDirective);
    }

    private static InvocationExpressionSyntax CreateContractResultExpression(TypeSyntax returnType)
    {
        var genericName = SyntaxFactory.GenericName(
            SyntaxFactory.Identifier("Result"),
            SyntaxFactory.TypeArgumentList(SyntaxFactory.SingletonSeparatedList(returnType)));
        var memberAccess = SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            SyntaxFactory.IdentifierName("Contract"),
            genericName);
        return SyntaxFactory.InvocationExpression(memberAccess);
    }

    private static bool IsSimpleEqualityReturnType(ITypeSymbol type)
    {
        return type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or
            SpecialType.System_SByte or SpecialType.System_Byte or
            SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64;
    }
}
