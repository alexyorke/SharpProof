using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // Whether an owner may read a captured reference after a delegate over it
    // exists, because forgetting the variable after writes covers all that can
    // replace it: a delegate run by unknown code, or reflection into its
    // target. The object it held keeps its identity, and unknown calls already
    // forget its contents. So the variable must be read and written by name
    // only, nothing may keep a fact about it by symbol, and its value may not
    // be a string, whose characters reflection can change.
    internal static bool CapturedReferencesCanBeForgotten(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation compilation,
        Func<ITypeSymbol, ITypeSymbol?> specialize, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        specialize = RepositoryParameterGuard.NotNull(specialize, nameof(specialize));
        var references = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var symbol in storage.IsDefault ? [] : storage)
        {
            var type = symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type;
            if (CSharpOperationSemantics.IsScalar(type))
            { continue; }
            if (specialize(type) is not { } actual || !IsForgettableCell(actual))
            { return false; }
            references.Add(symbol);
        }
        var declaration = owner.DeclaringSyntaxReferences.Length == 1 ? owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) : null;
        var body = declaration switch
        {
            BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            _ => (declaration as ArrowExpressionClauseSyntax)?.Expression
        };
        var remaining = MaximumWork;
        // A constructor initializer is a region the body's graph does not hold.
        if (!IsAdmittedOwner(owner) || owner.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            body == null || !compilation.ContainsSyntaxTree(body.SyntaxTree) ||
            declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword) ||
            body.DescendantNodesAndSelf().Any(node => --remaining < 0 ||
                node is LocalFunctionStatementSyntax function && !function.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                node is FixedStatementSyntax or UnsafeStatementSyntax or RefExpressionSyntax or RefTypeSyntax or MakeRefExpressionSyntax or
                    RefValueExpressionSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax ||
                node.IsKind(SyntaxKind.AddressOfExpression)) ||
            CompilationModelProvider.GetSemanticModel(compilation, body.SyntaxTree).GetOperation(body, cancellationToken) is not { } root)
        { return false; }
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
            { return false; }
        }
        return true;
    }

    // A reference other than a string, or a value from another assembly that
    // no member can change. A struct of the compilation may have its members
    // expanded over its own storage, so it stays out.
    private static bool IsForgettableCell(ITypeSymbol type)
    {
        return type.SpecialType != SpecialType.System_String &&
            (type.IsReferenceType || type.TypeKind == TypeKind.TypeParameter ||
                type is INamedTypeSymbol { IsValueType: true, IsReadOnly: true, IsRefLikeType: false, DeclaringSyntaxReferences.IsEmpty: true });
    }
}
