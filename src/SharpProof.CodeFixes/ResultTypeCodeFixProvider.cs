using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Simplification;

namespace SharpProof.CodeFixes;

/// <summary>Corrects the type argument of an incorrectly typed result intrinsic.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ResultTypeCodeFixProvider)), Shared]
public sealed class ResultTypeCodeFixProvider : CodeFixProvider
{
    private const string EquivalenceKey = "SharpProof.ResultReturnType";

    public override ImmutableArray<string> FixableDiagnosticIds => ["SP0024"];

    public override FixAllProvider GetFixAllProvider()
    {
        return ValidatedBatchFixer.Instance;
    }

    private sealed class ValidatedBatchFixer : FixAllProvider
    {
        internal static readonly FixAllProvider Instance = new ValidatedBatchFixer();

        public override IEnumerable<FixAllScope> GetSupportedFixAllScopes()
        {
            return WellKnownFixAllProviders.BatchFixer.GetSupportedFixAllScopes();
        }

        public override async Task<CodeAction?> GetFixAsync(FixAllContext fixAllContext)
        {
            fixAllContext = fixAllContext ?? throw new ArgumentNullException(nameof(fixAllContext));
            var action = await WellKnownFixAllProviders.BatchFixer.GetFixAsync(fixAllContext).ConfigureAwait(false);
            if (action == null)
            { return null; }

            // Two individually legal corrections can jointly change overload
            // resolution or invalidate an operator in the enclosing expression.
            var token = fixAllContext.CancellationToken;
            var operations = await action.GetOperationsAsync(token).ConfigureAwait(false);
            foreach (var edit in operations.OfType<ApplyChangesOperation>())
            {
                foreach (var change in edit.ChangedSolution.GetChanges(fixAllContext.Solution).GetProjectChanges())
                {
                    if (await CodeFixCompilationValidation.HasNewErrorsAsync(change.OldProject, change.NewProject, token).ConfigureAwait(false))
                    { return null; }
                }
            }

            return action;
        }
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document ?? throw new ArgumentException("A code-fix document is required.", nameof(context));
        // This provider is exported only for C# source documents, whose language
        // services supply both a syntax tree and a compilation semantic model.
        var root = (await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false))!;
        var model = (await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;

        foreach (var diagnostic in context.Diagnostics)
        {
            if (!diagnostic.Properties.TryGetValue("SharpProof.FixKind", out var fixKind) || fixKind != "ResultReturnType")
            {
                continue;
            }
            var invocation = root.FindNode(diagnostic.Location.SourceSpan)
                .FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (invocation == null || invocation.Span != diagnostic.Location.SourceSpan ||
                model.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol intrinsic ||
                !IsContractMethod(intrinsic, "Result", model.Compilation) || intrinsic.TypeArguments.Length != 1 ||
                invocation.ArgumentList.Arguments.Count != 0 ||
                model.GetEnclosingSymbol(invocation.SpanStart, context.CancellationToken) is not IMethodSymbol callable ||
                callable.ReturnsVoid || callable.IsAsync ||
                callable.ReturnType.TypeKind is TypeKind.Error or TypeKind.Pointer or TypeKind.FunctionPointer ||
                callable.ReturnType.IsRefLikeType || callable.ReturnType is ITypeParameterSymbol { AllowsRefLikeType: true } ||
                SymbolEqualityComparer.IncludeNullability.Equals(intrinsic.TypeArguments[0], callable.ReturnType))
            {
                continue;
            }

            // Do not repair unrelated placement/nesting errors or move any contract clause.
            var enclosingInvocation = invocation.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault();
            if (enclosingInvocation == null ||
                model.GetSymbolInfo(enclosingInvocation, context.CancellationToken).Symbol is not IMethodSymbol clause ||
                !IsContractMethod(clause, "Ensures", model.Compilation))
            {
                continue;
            }

            // Result has no value arguments from which to infer T. A bound
            // invocation therefore spells its generic name directly or as a member.
            var name = invocation.Expression is GenericNameSyntax direct
                ? direct
                : (GenericNameSyntax)((MemberAccessExpressionSyntax)invocation.Expression).Name;
            var argumentType = name.TypeArgumentList.Arguments[0];
            // Directives inside a compound type can pair with trivia outside it.
            // Exterior trivia alone cannot safely preserve that conditional text.
            if (argumentType.ContainsDirectives ||
                invocation.Ancestors().FirstOrDefault(static node => node is MethodDeclarationSyntax or LocalFunctionStatementSyntax) is { } method &&
                CompanionScaffolding.HasConditionalSignature(method, model, context.CancellationToken))
            { continue; }
            var replacement = SyntaxGenerator.GetGenerator(context.Document).TypeExpression(callable.ReturnType)
                .WithTriviaFrom(argumentType)
                .WithAdditionalAnnotations(Simplifier.Annotation);
            var marker = new SyntaxAnnotation();
            var updatedClause = enclosingInvocation.ReplaceNode(argumentType, replacement).WithAdditionalAnnotations(marker);
            var changedDocument = document.WithSyntaxRoot(root.ReplaceNode(enclosingInvocation, updatedClause));
            if (await CodeFixCompilationValidation.HasNewErrorsAsync(document.Project, changedDocument.Project, context.CancellationToken).ConfigureAwait(false))
            { continue; }
            // A dynamic result (including an indexed dynamic element) can turn
            // a conditional Ensures call into a runtime invocation with only a warning.
            var updatedModel = (await changedDocument.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))!;
            var updatedRoot = await updatedModel.SyntaxTree.GetRootAsync(context.CancellationToken).ConfigureAwait(false);
            var updatedCall = updatedRoot.GetAnnotatedNodes(marker).Single();
            if (updatedModel.GetOperation(updatedCall, context.CancellationToken) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation call ||
                !IsContractMethod(call.TargetMethod, "Ensures", updatedModel.Compilation))
            { continue; }
            context.RegisterCodeFix(
                CodeAction.Create(
                    CodeFixResources.GetString(nameof(CodeFixResources.MatchContractResultType_Title)),
                    _ => Task.FromResult(changedDocument),
                    EquivalenceKey),
                diagnostic);
        }
    }

    private static bool IsContractMethod(IMethodSymbol method, string name, Compilation compilation)
    {
        method = method ?? throw new ArgumentNullException(nameof(method));
        name = name ?? throw new ArgumentNullException(nameof(name));
        compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
        return method.Name == name && method.IsStatic &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")) &&
            method.ContainingAssembly.Identity.Name == "SharpProof.Attributes";
    }
}
