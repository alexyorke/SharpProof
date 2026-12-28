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

/// <summary>Propagates closed parameter preconditions from a called method to the caller's Contract.Requires prologue.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PropagateCalleePreconditionCodeFixProvider)), Shared]
public sealed class PropagateCalleePreconditionCodeFixProvider : CodeFixProvider
{
    private const string EquivalenceKey = "SharpProof.PropagateCalleePrecondition";

    public override ImmutableArray<string> FixableDiagnosticIds => ["SP0027", "SP0051"];

    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document ?? throw new ArgumentException("A code-fix document is required.", nameof(context));
        var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
        var model = (await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;
        if (model.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")?.ContainingAssembly.Name != "SharpProof.Attributes")
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            var invocation = root.FindNode(diagnostic.Location.SourceSpan)
                .FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (invocation == null ||
                invocation.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>() is not { Body: { } block } declaration ||
                declaration.DescendantTrivia().Any(static trivia => trivia.Kind() is SyntaxKind.IfDirectiveTrivia or
                    SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia) ||
                model.GetOperation(invocation, context.CancellationToken) is not IInvocationOperation call)
            {
                continue;
            }

            var enclosing = model.GetEnclosingSymbol(invocation.SpanStart, context.CancellationToken) as IMethodSymbol;
            if (enclosing == null ||
                !SymbolEqualityComparer.Default.Equals(enclosing, model.GetDeclaredSymbol(declaration, context.CancellationToken)))
            {
                continue;
            }

            var clauses = BuildMissingRequiresClauses(call, enclosing, block, model, context.CancellationToken);
            if (clauses.IsEmpty ||
                await HasExplicitRequirementsAsync(call.TargetMethod, document.Project.Solution, context.CancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var insertIndex = 0;
            while (insertIndex < block.Statements.Count &&
                   MoveContractClauseToPrologueCodeFixProvider.IsContractClauseStatement(block.Statements[insertIndex], model, context.CancellationToken))
            {
                insertIndex++;
            }

            var marker = new SyntaxAnnotation();
            var updatedBlock = block.WithStatements(block.Statements.InsertRange(insertIndex,
                clauses.Select(clause => clause.WithAdditionalAnnotations(marker))));
            var updatedRoot = ContractPrologueRefactoringProvider.EnsureSharpProofUsing(root.ReplaceNode(block, updatedBlock));
            var changedDocument = document.WithSyntaxRoot(updatedRoot);
            if (!await ContractPrologueRefactoringProvider.BindsContractClausesAsync(document.Project, changedDocument, marker, context.CancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            context.RegisterCodeFix(
                CodeAction.Create(
                    "Propagate callee precondition as Contract.Requires",
                    async cancellationToken => await Formatter.FormatAsync(changedDocument, cancellationToken: cancellationToken).ConfigureAwait(false),
                    EquivalenceKey),
                diagnostic);
        }
    }

    // An explicit requirement may be the violated clause. Copying an
    // unrelated attribute cannot fix it, even if every input is forwarded.
    private static async Task<bool> HasExplicitRequirementsAsync(IMethodSymbol method, Solution solution, CancellationToken cancellationToken)
    {
        foreach (var reference in (method.PartialImplementationPart ?? method).DeclaringSyntaxReferences)
        {
            var syntax = await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
            foreach (var invocation in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not (MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Requires" }
                    or SimpleNameSyntax { Identifier.ValueText: "Requires" }))
                { continue; }
                if (solution.GetDocument(reference.SyntaxTree) is not { } source ||
                    await source.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model ||
                    model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol
                    { Name: "Requires", ContainingType.Name: "Contract", ContainingAssembly.Name: "SharpProof.Attributes" })
                { return true; }
            }
        }
        return false;
    }

    private static ImmutableArray<StatementSyntax> BuildMissingRequiresClauses(
        IInvocationOperation call,
        IMethodSymbol enclosing,
        BlockSyntax block,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(
            block.Statements.Select(static s => s.NormalizeWhitespace().ToFullString()),
            StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<StatementSyntax>();
        var useIsNotNull = model.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp9 };
        var flow = model.AnalyzeDataFlow(block);

        foreach (var argument in call.Arguments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var attribute in argument.Parameter?.GetAttributes() ?? [])
            {
                var attrClass = attribute.AttributeClass;
                if (attrClass?.ContainingAssembly.Name != "SharpProof.Attributes" ||
                    attrClass.ContainingNamespace is not { Name: "Attributes", ContainingNamespace: { Name: "SharpProof", ContainingNamespace.IsGlobalNamespace: true } })
                {
                    continue;
                }

                if (argument.Value is not IParameterReferenceOperation { Parameter: { } callerParameter, Syntax: IdentifierNameSyntax name } ||
                    !SymbolEqualityComparer.Default.Equals(callerParameter.ContainingSymbol, enclosing) ||
                    flow is not { Succeeded: true } || flow.WrittenInside.Contains(callerParameter, SymbolEqualityComparer.Default))
                {
                    if (attrClass.Name is "NonNullAttribute" or "PositiveAttribute" or "InRangeAttribute")
                    { return []; }
                    continue;
                }
                var identifier = name.WithoutTrivia();
                ExpressionSyntax? condition = attrClass.Name switch
                {
                    "NonNullAttribute" => callerParameter.Type.SpecialType == SpecialType.System_String || !useIsNotNull
                        ? SyntaxFactory.BinaryExpression(
                            SyntaxKind.NotEqualsExpression,
                            callerParameter.Type.SpecialType is SpecialType.System_String or SpecialType.System_Object ? identifier :
                                SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)), identifier),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))
                        : SyntaxFactory.IsPatternExpression(
                            identifier,
                            SyntaxFactory.UnaryPattern(
                                SyntaxFactory.ConstantPattern(
                                    SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)))),
                    "PositiveAttribute" => SyntaxFactory.BinaryExpression(
                        SyntaxKind.GreaterThanExpression,
                        identifier,
                        SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                    "InRangeAttribute" when attribute.ConstructorArguments.Length == 2 &&
                        attribute.ConstructorArguments[0].Value is long min &&
                        attribute.ConstructorArguments[1].Value is long max =>
                        SyntaxFactory.BinaryExpression(
                            SyntaxKind.LogicalAndExpression,
                            SyntaxFactory.BinaryExpression(
                                SyntaxKind.GreaterThanOrEqualExpression,
                                identifier,
                                NumericLiteral(min)),
                            SyntaxFactory.BinaryExpression(
                                SyntaxKind.LessThanOrEqualExpression,
                                identifier,
                                NumericLiteral(max))),
                    _ => null
                };

                if (condition == null)
                {
                    continue;
                }

                var statement = ContractPrologueRefactoringProvider.CreateContractCallStatement("Requires", condition);
                if (existing.Add(statement.NormalizeWhitespace().ToFullString()))
                {
                    builder.Add(statement);
                }
            }
        }

        return builder.ToImmutable();
    }

    private static ExpressionSyntax NumericLiteral(long value)
    {
        if (value == long.MinValue)
        {
            return SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.LongKeyword)),
                SyntaxFactory.IdentifierName("MinValue"));
        }

        var negative = value < 0;
        var magnitude = negative ? -value : value;
        var token = magnitude <= int.MaxValue
            ? SyntaxFactory.Literal((int)magnitude)
            : SyntaxFactory.Literal(magnitude);
        ExpressionSyntax literal = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, token);
        return negative
            ? SyntaxFactory.PrefixUnaryExpression(SyntaxKind.UnaryMinusExpression, literal)
            : literal;
    }
}
