namespace SharpProof.Analyzer;

internal static class EquivalenceDiagnostics
{
    internal static void ValidateMethodAttributes(
        IMethodSymbol method,
        AnalyzerSession session,
        Action<Diagnostic> reportDiagnostic,
        CancellationToken cancellationToken)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        reportDiagnostic = ArgumentNullGuard.NotNull(reportDiagnostic, nameof(reportDiagnostic));
        cancellationToken.ThrowIfCancellationRequested();

        if (session.Attributes.EquivalentTo is null)
        {
            return;
        }

        var fallbackLocation = AnalyzerSyntaxHelpers.GetCallableDeclarationLocation(method, cancellationToken);
        foreach (var attribute in method.GetAttributes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.Attributes.IsEquivalentTo(attribute))
            {
                continue;
            }

            if (!EquivalenceGroupDiscovery.TryExtractEquivalenceId(attribute, out _))
            {
                var location = GetAttributeLocation(attribute, fallbackLocation, cancellationToken);
                reportDiagnostic(InvalidContractArgumentDiagnostics.Create(
                    "EquivalentTo",
                    DescribeArgument(attribute),
                    "an equivalence identifier must not be null, empty, or whitespace",
                    location));
            }
        }
    }

    internal static void ValidateCompilation(
        CompilationAnalysisContext context,
        AnalyzerSession session)
    {
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        var cancellationToken = context.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        if (session.Attributes.EquivalentTo is null)
        {
            return;
        }

        var groups = new Dictionary<string, List<(IMethodSymbol Method, string CallableId, Location Location)>>(StringComparer.Ordinal);
        var seenMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(context.Compilation.Assembly.GlobalNamespace);

        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            if (current is INamespaceSymbol namespaceSymbol)
            {
                foreach (var childNamespace in namespaceSymbol.GetNamespaceMembers())
                {
                    pending.Push(childNamespace);
                }
            }

            foreach (var childType in current.GetTypeMembers())
            {
                pending.Push(childType);
            }

            if (current is not INamedTypeSymbol typeSymbol)
            {
                continue;
            }

            foreach (var member in typeSymbol.GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member is not IMethodSymbol rawMethod ||
                    rawMethod.MethodKind != MethodKind.Ordinary ||
                    rawMethod.PartialImplementationPart is not null ||
                    rawMethod.DeclaringSyntaxReferences.IsDefaultOrEmpty)
                {
                    continue;
                }

                var method = AnalyzerSession.NormalizeMethod(rawMethod);
                if (!seenMethods.Add(method))
                {
                    continue;
                }

                var attributes = method.GetAttributes();
                if (attributes.IsDefaultOrEmpty)
                {
                    continue;
                }

                var firstTree = method.DeclaringSyntaxReferences[0].SyntaxTree;
                if (AnalyzerGeneratedCodePolicy.IsGenerated(method, firstTree, context.Compilation, cancellationToken))
                {
                    continue;
                }

                var seenIdsOnMethod = new HashSet<string>(StringComparer.Ordinal);
                Location? fallbackLocation = null;
                foreach (var attribute in attributes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!session.Attributes.IsEquivalentTo(attribute) ||
                        !EquivalenceGroupDiscovery.TryExtractEquivalenceId(attribute, out var id) ||
                        !seenIdsOnMethod.Add(id))
                    {
                        continue;
                    }

                    if (!groups.TryGetValue(id, out var members))
                    {
                        members = [];
                        groups.Add(id, members);
                    }

                    fallbackLocation ??= AnalyzerSyntaxHelpers.GetCallableDeclarationLocation(method, cancellationToken);
                    var callableId = DocumentationCommentId.CreateDeclarationId(method) ?? method.ToDisplayString();
                    members.Add((method, callableId, GetAttributeLocation(attribute, fallbackLocation, cancellationToken)));
                }
            }
        }

        foreach (var group in groups.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Value.Count < 2)
            {
                continue;
            }

            var ordered = group.Value
                .OrderBy(static member => member.CallableId, StringComparer.Ordinal)
                .ToImmutableArray();
            var anchor = ordered[0];
            var anchorName = anchor.Method.ContainingType.Name + "." + anchor.Method.Name;

            for (var index = 1; index < ordered.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = ordered[index];
                if (!EquivalenceGroupDiscovery.ValidateSignatureCompatibility(anchor.Method, candidate.Method, out var reason))
                {
                    var candidateName = candidate.Method.ContainingType.Name + "." + candidate.Method.Name;
                    context.ReportDiagnostic(InvalidContractArgumentDiagnostics.Create(
                        "EquivalentTo",
                        group.Key,
                        "method '" + candidateName + "' has an incompatible signature with '" + anchorName +
                            "' in equivalence group '" + group.Key + "': " + reason,
                        candidate.Location));
                }
            }
        }
    }

    private static Location GetAttributeLocation(
        AttributeData attribute,
        Location fallback,
        CancellationToken cancellationToken)
    {
        return attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation() ?? fallback;
    }

    private static string DescribeArgument(AttributeData attribute)
    {
        if (attribute.ConstructorArguments.Length == 0)
        {
            return "<missing>";
        }

        var value = attribute.ConstructorArguments[0].Value;
        return value is null ? "null" : "\"" + value + "\"";
    }
}
