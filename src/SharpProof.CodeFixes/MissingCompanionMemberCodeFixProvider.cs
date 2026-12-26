using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;

namespace SharpProof.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MissingCompanionMemberCodeFixProvider)), Shared]
public sealed class MissingCompanionMemberCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ["SPCF0004"];
    public override FixAllProvider? GetFixAllProvider()
    {
        return null;
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var contextDeclaration = root?.FindNode(context.Span).FirstAncestorOrSelf<TypeDeclarationSyntax>();
        var model = contextDeclaration == null ? null : await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (contextDeclaration == null || model?.GetDeclaredSymbol(contextDeclaration, context.CancellationToken) is not INamedTypeSymbol contextType)
        { return; }
        // Missing-member diagnostics normally point to the target method, even
        // when its companion is declared in a different document.
        var target = (CompanionScaffolding.ContractTarget(contextType, model.Compilation) ?? contextType).OriginalDefinition;
        var companions = CompanionScaffolding.FindCompanions(target, model.Compilation, context.CancellationToken);
        if (companions.Length != 1)
        { return; }
        var companion = companions[0];
        var contractTarget = CompanionScaffolding.ContractTarget(companion, model.Compilation);
        if (contractTarget == null || !companion.IsStatic || companion.ContainingType != null || companion.IsFileLocal ||
            contractTarget.IsGenericType && !contractTarget.IsUnboundGenericType ||
            !CompanionScaffolding.IsSupported(target) || target.TypeParameters.Length != companion.TypeParameters.Length)
        { return; }
        for (var index = 0; index < target.TypeParameters.Length; index++)
        {
            if (target.TypeParameters[index].Name != companion.TypeParameters[index].Name ||
                target.TypeParameters[index].ReferenceTypeConstraintNullableAnnotation != companion.TypeParameters[index].ReferenceTypeConstraintNullableAnnotation)
            { return; }
        }
        var generator = SyntaxGenerator.GetGenerator(context.Document);
        var targetShape = (TypeDeclarationSyntax)generator.Declaration(target);
        var companionShape = (TypeDeclarationSyntax)generator.Declaration(companion);
        if (SyntaxFactory.List(targetShape.ConstraintClauses).ToFullString() != SyntaxFactory.List(companionShape.ConstraintClauses).ToFullString())
        { return; }
        var missing = CompanionScaffolding.MissingByName(companion, target);
        if (missing.IsEmpty)
        { return; }
        // Inactive source has no symbols in this compilation. Check each
        // partial declaration before adding an unconditional method.
        var names = missing.Select(static method => method.Name).ToImmutableHashSet(StringComparer.Ordinal);
        foreach (var part in companion.DeclaringSyntaxReferences)
        {
            var syntax = await part.GetSyntaxAsync(context.CancellationToken).ConfigureAwait(false);
            if (syntax.DescendantTrivia().Where(static trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                .SelectMany(static trivia => SyntaxFactory.ParseTokens(trivia.ToString()))
                .Any(token => token.IsKind(SyntaxKind.IdentifierToken) && names.Contains(token.ValueText)))
            { return; }
        }
        var reference = companion.DeclaringSyntaxReferences.FirstOrDefault();
        if (reference == null || await reference.GetSyntaxAsync(context.CancellationToken).ConfigureAwait(false) is not ClassDeclarationSyntax declaration ||
            context.Document.Project.Solution.GetDocument(reference.SyntaxTree) is not { } document || document is SourceGeneratedDocument)
        { return; }
        // A whole partial declaration can be inactive and therefore absent
        // from DeclaringSyntaxReferences, even in a different document.
        if (declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            foreach (var tree in model.Compilation.SyntaxTrees)
            {
                var other = await tree.GetRootAsync(context.CancellationToken).ConfigureAwait(false);
                if (!other.ContainsDirectives)
                { continue; }
                var identifiers = other.DescendantTrivia().Where(static trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    .SelectMany(static trivia => SyntaxFactory.ParseTokens(trivia.ToString()))
                    .Where(static token => token.IsKind(SyntaxKind.IdentifierToken))
                    .Select(static token => token.ValueText).ToImmutableHashSet(StringComparer.Ordinal);
                if (identifiers.Contains(companion.Name) && identifiers.Overlaps(names))
                { return; }
            }
        }
        var companionModel = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        var annotationsEnabled = (companionModel!.GetNullableContext(declaration.CloseBraceToken.SpanStart) & NullableContext.AnnotationsEnabled) != 0;
        if (!await CompanionScaffolding.HasNullableContextAsync(target, context.Document.Project, annotationsEnabled, context.CancellationToken).ConfigureAwait(false))
        { return; }
        var companionRoot = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var marker = new SyntaxAnnotation();
        var members = missing.Select(method => (MemberDeclarationSyntax)CompanionScaffolding.Method(method ?? throw new ArgumentNullException(nameof(method)))
            .WithAdditionalAnnotations(marker)).ToArray();
        // Insert at the closing brace's lexical position, after its directives.
        // In particular, a trailing #endif must precede the generated methods.
        members[0] = members[0].WithLeadingTrivia(declaration.CloseBraceToken.LeadingTrivia.AddRange(members[0].GetLeadingTrivia()));
        var updated = declaration.WithCloseBraceToken(declaration.CloseBraceToken.WithLeadingTrivia(default(SyntaxTriviaList))).AddMembers(members);
        var updatedRoot = companionRoot!.ReplaceNode(declaration, updated);
        var changedDocument = document.WithSyntaxRoot(updatedRoot);
        if (await CodeFixCompilationValidation.HasNewErrorsAsync(document.Project, changedDocument.Project,
                context.CancellationToken).ConfigureAwait(false) ||
            await CodeFixCompilationValidation.RebindsExistingCodeAsync(changedDocument, marker, context.CancellationToken).ConfigureAwait(false))
        { return; }
        context.RegisterCodeFix(CodeAction.Create(
            CodeFixResources.GetString(nameof(CodeFixResources.AddMissingCompanionMembers_Title)),
            async cancellationToken =>
            {
                var changed = await Formatter.FormatAsync(changedDocument, Formatter.Annotation, cancellationToken: cancellationToken).ConfigureAwait(false);
                return changed.Project.Solution;
            },
            nameof(MissingCompanionMemberCodeFixProvider)), context.Diagnostics);
    }
}
