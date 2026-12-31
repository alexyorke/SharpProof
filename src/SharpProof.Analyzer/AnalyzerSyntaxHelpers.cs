namespace SharpProof.Analyzer;

internal static class AnalyzerSyntaxHelpers
{
    internal static (IArgumentOperation? First, IArgumentOperation? Second) FirstTwoArguments(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var offset = invocation.TargetMethod.IsExtensionMethod ? 1 : 0;
        IArgumentOperation? first = null;
        IArgumentOperation? second = null;
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Ordinal == offset)
            {
                first = argument;
            }
            else if (argument.Parameter?.Ordinal == offset + 1)
            {
                second = argument;
            }
        }

        return (first, second);
    }

    internal static Location GetCallableDeclarationLocation(SyntaxNode node)
    {
        node = RepositoryParameterGuard.NotNull(node, nameof(node));

        return node switch
        {
            MethodDeclarationSyntax method => method.Identifier.GetLocation(),
            PropertyDeclarationSyntax property => property.Identifier.GetLocation(),
            IndexerDeclarationSyntax indexer => indexer.ThisKeyword.GetLocation(),
            ConstructorDeclarationSyntax constructor => constructor.Identifier.GetLocation(),
            AccessorDeclarationSyntax accessor => accessor.Parent?.Parent switch
            {
                PropertyDeclarationSyntax property => property.Identifier.GetLocation(),
                IndexerDeclarationSyntax indexer => indexer.ThisKeyword.GetLocation(),
                _ => accessor.Keyword.GetLocation()
            },
            OperatorDeclarationSyntax operation => operation.OperatorToken.GetLocation(),
            ConversionOperatorDeclarationSyntax conversion =>
                conversion.ImplicitOrExplicitKeyword.GetLocation(),
            _ => node.GetLocation()
        };
    }

    internal static Location GetCallableDeclarationLocation(
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));

        var reference = method.DeclaringSyntaxReferences.FirstOrDefault();
        return reference == null
            ? FirstLocationOrNone(method.Locations)
            : GetCallableDeclarationLocation(reference.GetSyntax(cancellationToken));
    }

    internal static Location FirstLocationOrNone(ImmutableArray<Location> locations)
    {
        return locations.IsDefaultOrEmpty ? Location.None : locations[0];
    }

    internal static Location GetAttributeLocation(
        AttributeData attribute, Location fallback, CancellationToken cancellationToken)
    {
        return attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation() ?? fallback;
    }

    internal static Location GetAttributeLocation(
        AttributeData attribute, ISymbol symbol, CancellationToken cancellationToken)
    {
        return attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation() ??
            symbol.Locations.FirstOrDefault(static candidate => candidate.IsInSource) ??
            Location.None;
    }

    internal static Location GetAttributeLocation(AttributeData attribute, Location fallback)
    {
        var reference = attribute.ApplicationSyntaxReference;
        return reference?.SyntaxTree.GetLocation(reference.Span) ?? fallback;
    }

    internal static Location GetAttributeLocation(
        AttributeData attribute,
        Compilation compilation,
        Location fallback,
        CancellationToken cancellationToken)
    {
        var location = attribute.ApplicationSyntaxReference?
            .GetSyntax(cancellationToken)
            .GetLocation();
        return location?.SourceTree is { } tree &&
               compilation.ContainsSyntaxTree(tree)
            ? location
            : fallback;
    }
}
