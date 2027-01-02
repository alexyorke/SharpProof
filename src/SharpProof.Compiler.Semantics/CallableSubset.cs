namespace SharpProof.Compiler.Semantics;

internal static class CallableSubset
{
    internal static bool IsSupported(IMethodSymbol method, SyntaxNode declaration)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        return !CSharpOperationSemantics.HasSynchronizedValueTypeMember(method.ContainingType) &&
            (!method.IsAsync || TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true) || TotalLoweringContext.IsAsyncIterator(method)) &&
            method.TypeParameters.Length == 0 && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
            !IsUnsupportedType(method.ReturnType) &&
            !method.Parameters.Any(static parameter => IsUnsupportedType(parameter.Type, allowRefLike: true)) &&
            !ContainsUnsafeSyntax(declaration) && declaration is not TypeDeclarationSyntax &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.AnonymousFunction or MethodKind.Constructor or
                MethodKind.StaticConstructor or MethodKind.PropertyGet or MethodKind.PropertySet or
                MethodKind.ExplicitInterfaceImplementation or MethodKind.UserDefinedOperator or MethodKind.Conversion;
    }

    private static bool IsUnsupportedType(ITypeSymbol type, bool allowRefLike = false)
    {
        if (type.TypeKind is TypeKind.Dynamic or TypeKind.TypeParameter || CSharpOperationSemantics.IsPointerType(type))
        { return true; }
        if (type is IArrayTypeSymbol array)
        { return IsUnsupportedType(array.ElementType); }
        var named = (INamedTypeSymbol)type;
        return !allowRefLike && named.IsRefLikeType || named.TypeArguments.Any(static argument => IsUnsupportedType(argument));
    }

    private static bool ContainsUnsafeSyntax(SyntaxNode declaration)
    {
        return declaration.DescendantNodesAndSelf().Any(static node => node is UnsafeStatementSyntax) ||
            declaration.AncestorsAndSelf().Any(static node => Modifiers(node).Any(static modifier => modifier.IsKind(SyntaxKind.UnsafeKeyword)));
    }

    private static SyntaxTokenList Modifiers(SyntaxNode node)
    {
        return node switch
        {
            BaseMethodDeclarationSyntax method => method.Modifiers,
            BasePropertyDeclarationSyntax property => property.Modifiers,
            AccessorDeclarationSyntax accessor => accessor.Modifiers,
            LocalFunctionStatementSyntax localFunction => localFunction.Modifiers,
            TypeDeclarationSyntax type => type.Modifiers,
            DelegateDeclarationSyntax @delegate => @delegate.Modifiers,
            _ => default
        };
    }
}
