using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;

namespace SharpProof.CodeFixes;

internal static class CompanionScaffolding
{
    internal static bool IsSupported(INamedTypeSymbol target)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(target, nameof(target));
        return CompanionEligibility.IsSupported(target);
    }

    internal static MethodDeclarationSyntax Method(IMethodSymbol target)
    {
        if (target == null)
        { throw new ArgumentNullException(nameof(target)); }
        using var workspace = new AdhocWorkspace();
        var generator = SyntaxGenerator.GetGenerator(workspace, LanguageNames.CSharp);
        var method = (MethodDeclarationSyntax)generator.Declaration(target);
        method = method.WithConstraintClauses(PreserveNullableConstraints(method.ConstraintClauses, target.TypeParameters));
        // Extension syntax is unnecessary for a companion and can change overload
        // resolution for existing calls when the new file joins the compilation.
        var parameters = new List<ParameterSyntax>();
        for (var index = 0; index < method.ParameterList.Parameters.Count; index++)
        {
            parameters.Add(method.ParameterList.Parameters[index].WithModifiers(ParameterModifiers(target.Parameters[index])));
        }
        method = method.WithParameterList(method.ParameterList.WithParameters(SyntaxFactory.SeparatedList(parameters)));
        var returnType = (TypeSyntax)generator.TypeExpression(target.ReturnType);
        method = method.WithReturnType(target.ReturnsByRef || target.ReturnsByRefReadonly
            ? SyntaxFactory.RefType(returnType).WithReadOnlyKeyword(target.ReturnsByRefReadonly ? SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword) : default)
            : returnType);
        method = method.WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
            .WithExplicitInterfaceSpecifier(null).WithExpressionBody(null).WithSemicolonToken(default)
            .WithBody(SyntaxFactory.Block(SyntaxFactory.ThrowStatement(SyntaxFactory.ObjectCreationExpression(
                SyntaxFactory.ParseName("global::System.NotImplementedException")).WithArgumentList(SyntaxFactory.ArgumentList()))));
        if (!target.IsStatic)
        {
            var name = "receiver";
            while (target.Parameters.Any(parameter => (parameter ?? throw new ArgumentNullException(nameof(parameter))).Name == name) ||
                target.TypeParameters.Any(parameter => (parameter ?? throw new ArgumentNullException(nameof(parameter))).Name == name))
            { name = "_" + name; }
            var receiver = SyntaxFactory.Parameter(SyntaxFactory.Identifier(name))
                .WithType((TypeSyntax)generator.TypeExpression(target.ContainingType));
            method = method.WithParameterList(method.ParameterList.WithParameters(method.ParameterList.Parameters.Insert(0, receiver)));
        }
        return method.WithAdditionalAnnotations(Formatter.Annotation);
    }

    internal static ClassDeclarationSyntax Companion(INamedTypeSymbol target)
    {
        if (target == null)
        { throw new ArgumentNullException(nameof(target)); }
        using var workspace = new AdhocWorkspace();
        var generator = SyntaxGenerator.GetGenerator(workspace, LanguageNames.CSharp);
        var original = (TypeDeclarationSyntax)generator.Declaration(target);
        var parameters = original.TypeParameterList;
        if (parameters != null)
        {
            var builder = new List<TypeParameterSyntax>();
            foreach (var parameter in parameters.Parameters)
            { builder.Add(parameter.WithVarianceKeyword(default)); }
            parameters = parameters.WithParameters(SyntaxFactory.SeparatedList(builder));
        }
        var declaration = SyntaxFactory.ClassDeclaration(target.Name + "Contracts")
            .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(target.DeclaredAccessibility == Accessibility.Public ? SyntaxKind.PublicKeyword : SyntaxKind.InternalKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
            .WithTypeParameterList(parameters).WithConstraintClauses(PreserveNullableConstraints(original.ConstraintClauses, target.TypeParameters));
        var attributeTarget = target.IsGenericType ? target.ConstructUnboundGenericType() : target;
        var attribute = SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::SharpProof.Attributes.ContractFor"))
            .WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.AttributeArgument(SyntaxFactory.TypeOfExpression((TypeSyntax)generator.TypeExpression(attributeTarget))))));
        declaration = declaration.AddAttributeLists(SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attribute)));
        foreach (var method in target.GetMembers().OfType<IMethodSymbol>())
        {
            if (method.MethodKind == MethodKind.Ordinary && !method.IsImplicitlyDeclared)
            { declaration = declaration.AddMembers(Method(method)); }
        }
        return declaration.WithAdditionalAnnotations(Formatter.Annotation);
    }

    internal static ImmutableArray<IMethodSymbol> MissingByName(INamedTypeSymbol companion, INamedTypeSymbol target)
    {
        if (companion == null)
        { throw new ArgumentNullException(nameof(companion)); }
        if (target == null)
        { throw new ArgumentNullException(nameof(target)); }
        var missing = ImmutableArray.CreateBuilder<IMethodSymbol>();
        foreach (var method in target.GetMembers().OfType<IMethodSymbol>())
        {
            if (method.MethodKind == MethodKind.Ordinary && !method.IsImplicitlyDeclared && companion.GetMembers(method.Name).Length == 0 &&
                method.Name != companion.Name)
            { missing.Add(method); }
        }
        return missing.ToImmutable();
    }

    internal static string NamespaceName(INamespaceSymbol symbol)
    {
        if (symbol == null)
        { throw new ArgumentNullException(nameof(symbol)); }
        var parts = new Stack<string>();
        for (var current = symbol; !current.IsGlobalNamespace; current = current.ContainingNamespace)
        { parts.Push("@" + current.Name); }
        return string.Join(".", parts);
    }

    internal static async Task<bool> HasNullableContextAsync(INamedTypeSymbol target, Project project, bool annotationsEnabled, CancellationToken cancellationToken)
    {
        if (target == null)
        { throw new ArgumentNullException(nameof(target)); }
        if (project == null)
        { throw new ArgumentNullException(nameof(project)); }
        foreach (var reference in target.DeclaringSyntaxReferences.Concat(target.GetMembers().OfType<IMethodSymbol>()
            .SelectMany(static method => (method ?? throw new ArgumentNullException(nameof(method))).DeclaringSyntaxReferences)))
        {
            var document = project.Solution.GetDocument(reference.SyntaxTree);
            if (document == null)
            { return false; }
            // The scaffold is unconditional. Keep it out of configurations
            // where the target or a method signature might be absent.
            var declaration = await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (model != null && HasConditionalSignature(declaration, model, cancellationToken))
            { return false; }
            if (model == null || ((model.GetNullableContext(reference.Span.Start) & NullableContext.AnnotationsEnabled) != 0) != annotationsEnabled)
            { return false; }
        }
        return true;
    }

    internal static bool HasConditionalSignature(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(declaration, nameof(declaration));
        global::SharpProof.Internal.CodeFixInputValidation.Require(model, nameof(model));
        var signatureEnd = declaration switch
        {
            TypeDeclarationSyntax type => type.OpenBraceToken.SpanStart,
            MethodDeclarationSyntax method => method.Body?.SpanStart ?? method.ExpressionBody?.SpanStart ?? declaration.Span.End,
            LocalFunctionStatementSyntax local => local.Body?.SpanStart ?? local.ExpressionBody?.SpanStart ?? declaration.Span.End,
            _ => declaration.Span.End
        };
        if (IsConditional(declaration.SyntaxTree.GetRoot(cancellationToken), declaration.SpanStart, signatureEnd))
        { return true; }
        // Global imports may be declared in another source file and select
        // a different type in a different build configuration.
        foreach (var name in declaration.DescendantNodes(node => node.SpanStart < signatureEnd)
            .OfType<SimpleNameSyntax>().TakeWhile(node => node.SpanStart < signatureEnd))
        {
            if (name is IdentifierNameSyntax identifier && model.GetAliasInfo(identifier, cancellationToken) is { } alias)
            {
                if (alias.DeclaringSyntaxReferences.Any(import =>
                    IsConditional(import.SyntaxTree.GetRoot(cancellationToken), import.Span.Start, import.Span.End)))
                { return true; }
            }
            else if (model.GetSymbolInfo(name, cancellationToken).Symbol is INamedTypeSymbol type)
            {
                foreach (var scope in model.GetImportScopes(name.SpanStart, cancellationToken))
                {
                    if (scope.Imports.Any(import => import.DeclaringSyntaxReference is { } directive &&
                        SymbolEqualityComparer.Default.Equals(import.NamespaceOrType, type.ContainingSymbol) &&
                        IsConditional(directive.SyntaxTree.GetRoot(cancellationToken), directive.Span.Start, directive.Span.End)))
                    { return true; }
                }
            }
        }
        return false;
    }

    private static bool IsConditional(SyntaxNode root, int start, int signatureEnd)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(root, nameof(root));
        var depth = 0;
        var conditionalStart = 0;
        foreach (var directive in root.DescendantTrivia().TakeWhile(trivia => trivia.SpanStart < signatureEnd))
        {
            if (directive.SpanStart >= start &&
                directive.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia or
                    SyntaxKind.ElifDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia)
            { return true; }
            if (directive.IsKind(SyntaxKind.IfDirectiveTrivia))
            {
                if (depth++ == 0)
                { conditionalStart = directive.SpanStart; }
            }
            else if (directive.IsKind(SyntaxKind.EndIfDirectiveTrivia))
            {
                // A conditional import can change the meaning of an
                // otherwise unconditional signature. Scaffolds spell the
                // bound types and do not copy the source file's imports.
                if (--depth == 0 && root.DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                    .OfType<UsingDirectiveSyntax>().Any(import => import.SpanStart > conditionalStart && import.SpanStart < directive.SpanStart))
                { return true; }
            }
        }
        return depth != 0;
    }

    // Entire declarations in disabled source are missing from the active
    // compilation's symbols, including partial declarations in other files.
    internal static async Task<bool> HasInactiveCompanionAsync(Compilation compilation, string name,
        ImmutableHashSet<string>? missingMembers, CancellationToken cancellationToken)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(compilation, nameof(compilation));
        global::SharpProof.Internal.CodeFixInputValidation.Require(name, nameof(name));
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            if (!root.ContainsDirectives)
            { continue; }
            var identifiers = root.DescendantTrivia().Where(static trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                .SelectMany(static trivia => SyntaxFactory.ParseTokens(trivia.ToString()))
                .Where(static token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(static token => token.ValueText).ToImmutableHashSet(StringComparer.Ordinal);
            if (identifiers.Contains(name) && (missingMembers == null || identifiers.Overlaps(missingMembers)))
            { return true; }
        }
        return false;
    }

    internal static INamedTypeSymbol? ContractTarget(INamedTypeSymbol companion, Compilation compilation)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(companion, nameof(companion));
        global::SharpProof.Internal.CodeFixInputValidation.Require(compilation, nameof(compilation));
        return CompanionEligibility.ContractTarget(companion, compilation);
    }

    internal static ImmutableArray<INamedTypeSymbol> FindCompanions(INamedTypeSymbol target, Compilation compilation, CancellationToken cancellationToken)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(target, nameof(target));
        global::SharpProof.Internal.CodeFixInputValidation.Require(compilation, nameof(compilation));
        return CompanionEligibility.FindCompanions(target, compilation, cancellationToken);
    }

    private static SyntaxList<TypeParameterConstraintClauseSyntax> PreserveNullableConstraints(
        SyntaxList<TypeParameterConstraintClauseSyntax> clauses, ImmutableArray<ITypeParameterSymbol> parameters)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(clauses, nameof(clauses));
        global::SharpProof.Internal.CodeFixInputValidation.Require(parameters.IsDefault ? null : (object)parameters, nameof(parameters));
        foreach (var parameter in parameters)
        {
            global::SharpProof.Internal.CodeFixInputValidation.Require(parameter, nameof(parameters));
            if (!parameter.HasReferenceTypeConstraint || parameter.ReferenceTypeConstraintNullableAnnotation != NullableAnnotation.Annotated)
            { continue; }
            for (var index = 0; index < clauses.Count; index++)
            {
                var clause = clauses[index];
                if (clause.Name.Identifier.ValueText != parameter.Name)
                { continue; }
                var constraints = clause.Constraints;
                foreach (var constraint in clause.Constraints.OfType<ClassOrStructConstraintSyntax>())
                {
                    if (constraint.ClassOrStructKeyword.IsKind(SyntaxKind.ClassKeyword))
                    {
                        constraints = constraints.Replace(constraint, constraint.WithQuestionToken(SyntaxFactory.Token(SyntaxKind.QuestionToken)));
                    }
                }
                clauses = clauses.Replace(clause, clause.WithConstraints(constraints));
            }
        }
        return clauses;
    }

    private static SyntaxTokenList ParameterModifiers(IParameterSymbol parameter)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(parameter, nameof(parameter));
        var modifiers = new List<SyntaxToken>();
        if (parameter.IsParams)
        { modifiers.Add(SyntaxFactory.Token(SyntaxKind.ParamsKeyword)); }
        if (parameter.ScopedKind != ScopedKind.None && parameter.RefKind != RefKind.Out)
        { modifiers.Add(SyntaxFactory.Token(SyntaxKind.ScopedKeyword)); }
        switch (parameter.RefKind)
        {
            case RefKind.Ref:
                modifiers.Add(SyntaxFactory.Token(SyntaxKind.RefKeyword));
                break;
            case RefKind.Out:
                modifiers.Add(SyntaxFactory.Token(SyntaxKind.OutKeyword));
                break;
            case RefKind.In:
                modifiers.Add(SyntaxFactory.Token(SyntaxKind.InKeyword));
                break;
            case RefKind.RefReadOnlyParameter:
                modifiers.Add(SyntaxFactory.Token(SyntaxKind.RefKeyword));
                modifiers.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));
                break;
            default:
                break;
        }
        return SyntaxFactory.TokenList(modifiers);
    }

}
