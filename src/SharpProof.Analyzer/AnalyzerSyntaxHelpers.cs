namespace SharpProof.Analyzer;

internal static class AnalyzerSyntaxHelpers
{
    // Roslyn lists arguments in evaluation order. Read the first two parameters
    // in declaration order, skipping the implicit receiver of an extension call.
    internal static (IArgumentOperation? First, IArgumentOperation? Second) FirstTwoArguments(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var offset = invocation.TargetMethod.IsExtensionMethod && invocation.Arguments.FirstOrDefault() is { IsImplicit: true } ? 1 : 0;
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
            ? method.Locations.FirstOrDefault() ?? Location.None
            : GetCallableDeclarationLocation(reference.GetSyntax(cancellationToken));
    }
}
