using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    internal static HashSet<ISymbol>? ForgettableCapturedReferences(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation compilation,
        Func<ITypeSymbol, ITypeSymbol?> specialize, ImmutableArray<IOperation> original, CancellationToken cancellationToken)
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
        // Local method groups have the same callback exposure as lambdas.
        // Only their own declarations can share the tracked closure cells.
        HashSet<int>? groups = null;
        foreach (var operation in original)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is IMethodReferenceOperation { Parent: IDelegateCreationOperation,
                    Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } method } &&
                SymbolEqualityComparer.Default.Equals(method.ContainingSymbol, owner) &&
                method.DeclaringSyntaxReferences.Length == 1)
            { (groups ??= []).Add(method.DeclaringSyntaxReferences[0].Span.Start); }
        }
        if (!IsAdmittedOwner(owner) || body == null || !compilation.ContainsSyntaxTree(body.SyntaxTree) ||
            declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword) ||
            body.DescendantNodesAndSelf(node => node == body || node is not AnonymousFunctionExpressionSyntax).Any(node => --remaining < 0 ||
                node is LocalFunctionStatementSyntax function && !function.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                    groups?.Contains(function.SpanStart) != true ||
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
            if (--remaining < 0 || variable != null && references.Contains(variable) &&
                (operation.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } ||
                    operation.Syntax.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 }))
            { return null; }
        }
        return references;
    }

    private static bool IsForgettableCell(ITypeSymbol type)
    {
        return type.SpecialType != SpecialType.System_String &&
            (type.IsReferenceType || type.TypeKind == TypeKind.TypeParameter ||
                type is INamedTypeSymbol { IsValueType: true, IsRefLikeType: false, DeclaringSyntaxReferences.IsEmpty: true } named &&
                    (named.IsReadOnly || named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T));
    }
}
