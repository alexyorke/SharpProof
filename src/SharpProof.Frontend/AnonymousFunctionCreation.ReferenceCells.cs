using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // Whether an owner may read captured references after a delegate over them
    // exists, because forgetting each forgettable variable after writes covers
    // all that can replace it (a delegate run by unknown code, or reflection
    // into its target) while any remaining non-scalar capture (such as a
    // string or source struct) is never read after exposure. The object a
    // forgettable variable held keeps its identity, and unknown calls already
    // forget its contents. So each forgotten variable must be read and written
    // by name only, and nothing may keep a fact about it by symbol.
    internal static HashSet<ISymbol>? ForgettableCapturedReferences(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation compilation,
        Func<ITypeSymbol, ITypeSymbol?> specialize, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        specialize = RepositoryParameterGuard.NotNull(specialize, nameof(specialize));
        var references = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var unforgettables = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var symbol in storage.IsDefault ? [] : storage)
        {
            var type = symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type;
            if (CSharpOperationSemantics.IsScalar(type))
            { continue; }
            if (specialize(type) is { } actual && IsForgettableCell(actual))
            { references.Add(symbol); }
            else
            { unforgettables.Add(symbol); }
        }
        if (unforgettables.Count != 0 &&
            !StorageUnreadAfterExposure(owner, unforgettables, storage, compilation, null, cancellationToken, allowDelegateLocal: true))
        { return null; }
        var declaration = owner.DeclaringSyntaxReferences.Length == 1 ? owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) : null;
        var body = declaration switch
        {
            BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            _ => (declaration as ArrowExpressionClauseSyntax)?.Expression
        };
        var remaining = MaximumWork;
        // A constructor initializer is a region the body's graph does not hold.
        // A by-reference parameter refers to storage that exists before the
        // call, so it never aliases this invocation's closure frame.
        if (!IsAdmittedOwner(owner) || body == null || !compilation.ContainsSyntaxTree(body.SyntaxTree) ||
            declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword) ||
            body.DescendantNodesAndSelf(node => node == body || node is not AnonymousFunctionExpressionSyntax).Any(node => --remaining < 0 ||
                node is LocalFunctionStatementSyntax function && !function.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                node is FixedStatementSyntax or UnsafeStatementSyntax or RefExpressionSyntax or RefTypeSyntax or MakeRefExpressionSyntax or
                    RefValueExpressionSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax ||
                node.IsKind(SyntaxKind.AddressOfExpression)) ||
            CompilationModelProvider.GetSemanticModel(compilation, body.SyntaxTree).GetOperation(body, cancellationToken) is not { } root)
        { return null; }
        foreach (var operation in root.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variable = operation switch
            {
                ILocalReferenceOperation local => (ISymbol)local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null
            };
            // A by-reference argument hands out the variable itself. A lambda
            // that assigns a captured reference is refused at its creation.
            if (--remaining < 0 || variable != null && references.Contains(variable) &&
                (operation.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } ||
                    operation.Syntax.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 }))
            { return null; }
        }
        return references;
    }

    // A reference other than a string, or a value from another assembly that
    // no member can change. A struct of the compilation may have its members
    // expanded over its own storage, so it stays out.
    private static bool IsForgettableCell(ITypeSymbol type)
    {
        return type.SpecialType != SpecialType.System_String &&
            (type.IsReferenceType || type.TypeKind == TypeKind.TypeParameter ||
                type is INamedTypeSymbol { IsValueType: true, IsRefLikeType: false, DeclaringSyntaxReferences.IsEmpty: true } named &&
                    (named.IsReadOnly || named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T));
    }
}
