namespace SharpProof.Analyzer;

// Compares the validation that documentation states with what the code does.
// For a method that is not an HTTP entry, the evidence on a parameter is its
// declarations (attributes and Contract.Requires) together with its runtime guards.
// For an HTTP entry handler, which no in-program caller checks, the evidence is
// the runtime guards together with the DataAnnotations and required-ness the
// framework applies. A property's evidence is its DataAnnotations Range. OpenAPI
// parameter constraints are compared with the handler's evidence and documentation.
// A claim is an entry a person accepted in the review sidecar, so the analyzer
// reads no documentation prose itself. Evidence the readers cannot establish exactly
// leaves its subject silent.
internal static class DocumentedValidationAnalyzer
{
    private static readonly DeclaredValidation RequiredFact = new(true, null, null, false);

    private static readonly Reasons ParameterReasons = new(
        "neither a NonNull attribute, a Contract.Requires clause, nor a runtime guard makes it non-null",
        "neither a Positive or InRange attribute, a Contract.Requires clause, nor a runtime guard bounds it",
        "its declarations and runtime guards admit ");

    private static readonly Reasons ReturnReasons = new(
        "no [return: NonNull] attribute or Contract.Ensures makes the result non-null",
        "no [return: Positive], [return: InRange] attribute or Contract.Ensures bounds it",
        "its declared contract admits ");

    private static readonly Reasons PropertyReasons = new(
        string.Empty,
        string.Empty,
        "its DataAnnotations admit ");

    internal static void Validate(CompilationAnalysisContext context, Func<AnalyzerSession> sessionFactory)
    {
        sessionFactory = RepositoryParameterGuard.NotNull(sessionFactory, nameof(sessionFactory));
        // The session is created only when a suppression needs it, so a compilation with no
        // SharpProof suppression creates none.
        var session = new Lazy<AnalyzerSession>(sessionFactory);
        var compilation = context.Compilation;
        var cancellationToken = context.CancellationToken;
        var entries = HttpEntryCatalog.Collect(compilation, cancellationToken);
        var openApi = OpenApiDocumentReader.Find(context.Options.AdditionalFiles, cancellationToken);
        var sidecar = ClaimReviewSidecar.Read(context.Options.AdditionalFiles, cancellationToken);
        // Lambda handlers are compared only with OpenAPI schemas.
        var inspectBodies = openApi is not null && !entries.IsEmpty;
        foreach (var tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AnalyzerGeneratedCodePolicy.IsGenerated(tree, compilation, cancellationToken))
            {
                continue;
            }

            if (!AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) || model is null)
            {
                continue;
            }

            var root = tree.GetRoot(cancellationToken);
            // Only registered lambda handlers can occur inside member bodies.
            foreach (var node in root.DescendantNodes(inspectBodies
                         ? null
                         : static current => current is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax))
            {
                switch (node)
                {
                    case MethodDeclarationSyntax declaration:
                        if (entries.IsEmpty && !declaration.HasStructuredTrivia && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
                        {
                            continue;
                        }
                        // Without reviewed claims only parameter checks can report, even on HTTP entries.
                        if (sidecar.IsEmpty && declaration.ParameterList.Parameters.Count == 0)
                        {
                            continue;
                        }
                        if (model.GetDeclaredSymbol(declaration, cancellationToken) is not IMethodSymbol method ||
                            Suppressed(method, session, cancellationToken))
                        {
                            continue;
                        }

                        // An endpoint's handler overrides a framework method, so it is not an ordinary candidate.
                        if (HttpEntryCatalog.IsEndpointHandler(method))
                        {
                            if (entries.TryGetValue(method, out var endpointRoutes))
                            {
                                AnalyzeEndpointHandler(compilation, method, endpointRoutes, openApi, context.ReportDiagnostic, cancellationToken);
                            }

                            continue;
                        }

                        if (!IsCandidate(method))
                        {
                            continue;
                        }

                        var routes = entries.TryGetValue(method, out var registered)
                            ? registered
                            : ImmutableArray<HttpEntryRoute>.Empty;
                        var documentation = method.GetDocumentationCommentXml(cancellationToken: cancellationToken) ?? string.Empty;
                        var documented = !string.IsNullOrWhiteSpace(documentation);
                        if (!documented && routes.IsEmpty)
                        {
                            continue;
                        }

                        var resolution = EffectiveContractSourceResolver
                            .ForCompilation(compilation, cancellationToken)
                            .Resolve(method, null, cancellationToken);

                        // A companion's contract declares another method's clauses, and a
                        // failed binding has no reliable contract. Neither is compared.
                        if (resolution.UsesCompanion || resolution.Failure != ContractBindingFailure.None)
                        {
                            continue;
                        }

                        AnalyzeMethod(
                            compilation,
                            method,
                            documented,
                            ReviewMethodClaims(method, documentation, sidecar, context.ReportDiagnostic),
                            routes,
                            resolution,
                            openApi,
                            context.ReportDiagnostic,
                            cancellationToken);
                        break;

                    case PropertyDeclarationSyntax declaration:
                        // With no review entries only a Range can produce a diagnostic.
                        // Overrides and partial properties can acquire it elsewhere.
                        if (sidecar.IsEmpty && declaration.AttributeLists.Count == 0 &&
                            !declaration.Modifiers.Any(SyntaxKind.OverrideKeyword) &&
                            !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
                        {
                            continue;
                        }
                        if (model.GetDeclaredSymbol(declaration, cancellationToken) is IPropertySymbol property &&
                            !SuppressedProperty(property, session, cancellationToken))
                        {
                            AnalyzeProperty(property, sidecar, context.ReportDiagnostic, cancellationToken);
                        }
                        break;

                    case AnonymousFunctionExpressionSyntax lambda when openApi is not null:
                        if (model.GetSymbolInfo(lambda, cancellationToken).Symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } handler &&
                            entries.TryGetValue(handler, out var lambdaRoutes) &&
                            !Suppressed(handler, session, cancellationToken))
                        {
                            AnalyzeHandlerLambda(compilation, handler, lambdaRoutes, openApi, context.ReportDiagnostic, cancellationToken);
                        }
                        break;
                }
            }
        }
    }

    // An endpoint's request object carries the values its route and body bind, so each of its
    // properties is compared with the OpenAPI parameter of the same name. The property's
    // DataAnnotations, the runtime checks the handler makes on it, and the rules its
    // FluentValidation validator declares are its evidence.
    private static void AnalyzeEndpointHandler(
        Compilation compilation,
        IMethodSymbol handler,
        ImmutableArray<HttpEntryRoute> routes,
        OpenApiDocument? openApi,
        Action<Diagnostic> report,
        CancellationToken cancellationToken)
    {
        if (openApi is null)
        {
            return;
        }

        var request = handler.Parameters.FirstOrDefault(static parameter => !IsCancellationToken(parameter.Type));
        if (request is null)
        {
            return;
        }

        var rules = FluentValidationRules.ForRequest(compilation, request.Type);
        var annotated = HttpEntryCatalog.DataAnnotationsEnforcedByFastEndpoints(compilation, rules);
        CompareObjectProperties(compilation, handler, request, routes, openApi, annotated, rules, DeclarationScope.Members, report, cancellationToken);
    }

    // The properties of an object a handler binds from the request, such as an endpoint's
    // request or a body parameter. Each is compared with the OpenAPI parameter or request body
    // property of its name, with the DataAnnotations it declares and the runtime checks the
    // handler makes on it.
    private static void CompareObjectProperties(
        Compilation compilation,
        IMethodSymbol handler,
        IParameterSymbol bound,
        ImmutableArray<HttpEntryRoute> routes,
        OpenApiDocument openApi,
        bool annotated,
        FluentRules rules,
        DeclarationScope memberScope,
        Action<Diagnostic> report,
        CancellationToken cancellationToken)
    {
        // A collection of objects binds its elements, so the elements' properties are compared with
        // the request body's elements. Runtime checks are read only on the bound object's own
        // properties, so an element's evidence is its DataAnnotations.
        var element = HttpEntryCatalog.BodyElementType(bound.Type);
        // Query collection elements have indexed parameter names and do
        // not share the schema of a separate JSON body collection.
        if (element != null && memberScope == DeclarationScope.Parameters)
        { return; }
        var scope = element is null ? memberScope : DeclarationScope.Elements;
        var guards = RuntimeGuardReader.Read(compilation, handler, cancellationToken, bound);
        foreach (var property in HttpEntryCatalog.RequestProperties(element ?? bound.Type))
        {
            var runtime = guards.TryGetValue(property, out var guard) ? guard : DeclaredValidation.None;
            var evidence = runtime
                .And(annotated ? HttpEntryCatalog.DataAnnotationValidation(HttpEntryCatalog.PropertyAnnotations(property), includeRequired: true) : DeclaredValidation.None)
                .And(rules.ForProperty(property.Name));
            var location = FirstLocation(property.Locations);
            CompareOpenApi(
                scope == DeclarationScope.Parameters ? HttpEntryCatalog.RequestBinding(property, bound) : (property.Name, null),
                property.Type,
                routes,
                ImmutableArray<DocumentedClaim>.Empty,
                evidence,
                openApi,
                scope,
                location.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree) ? location : FirstLocation(bound.Locations),
                report);
        }
    }

    private static bool IsCancellationToken(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { Name: "CancellationToken" } &&
            NamespaceNames.Of(type.ContainingNamespace) == "System.Threading";
    }

    // A lambda handler has no XML documentation or contract, so only what it enforces at
    // runtime and what its parameters declare are compared with the OpenAPI document.
    private static void AnalyzeHandlerLambda(
        Compilation compilation,
        IMethodSymbol handler,
        ImmutableArray<HttpEntryRoute> routes,
        OpenApiDocument openApi,
        Action<Diagnostic> report,
        CancellationToken cancellationToken)
    {
        var guards = RuntimeGuardReader.Read(compilation, handler, cancellationToken);
        var annotated = HttpEntryCatalog.DataAnnotationsEnforced(compilation, handler);
        foreach (var parameter in handler.Parameters)
        {
            if (HttpEntryCatalog.IsBodyParameter(parameter))
            {
                CompareObjectProperties(compilation, handler, parameter, routes, openApi, annotated, FluentRules.None, DeclarationScope.Body, report, cancellationToken);
            }

            if (parameter.RefKind != RefKind.None)
            {
                continue;
            }

            var runtime = guards.TryGetValue(parameter, out var guard) ? guard : DeclaredValidation.None;
            var evidence = runtime
                .And(annotated ? HttpEntryCatalog.DeclaredFrameworkValidation(parameter) : DeclaredValidation.None)
                .And(HttpEntryCatalog.IsRequestBound(parameter) ? RequiredFact : DeclaredValidation.None);
            CompareOpenApi(
                HttpEntryCatalog.RequestBinding(parameter),
                parameter.Type,
                routes,
                ImmutableArray<DocumentedClaim>.Empty,
                evidence,
                openApi,
                DeclarationScope.Parameters,
                FirstLocation(parameter.Locations),
                report);
        }
    }

    // The accepted claims of each parameter and of the return value, keyed by parameter
    // name, with the return value under DocumentationText.ReturnKey. Only text that
    // matches an entry's key is affected.
    private static ImmutableDictionary<string, ImmutableArray<DocumentedClaim>> ReviewMethodClaims(
        IMethodSymbol method,
        string documentation,
        ClaimReviewSidecar sidecar,
        Action<Diagnostic> report)
    {
        if (sidecar.IsEmpty || (method.ReturnsVoid && method.Parameters.IsEmpty) ||
            DocumentationText.Parse(documentation) is not { } member)
        {
            return ImmutableDictionary<string, ImmutableArray<DocumentedClaim>>.Empty;
        }

        var claims = ImmutableDictionary.CreateBuilder<string, ImmutableArray<DocumentedClaim>>(StringComparer.Ordinal);
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None ||
                DocumentationText.ParameterText(member, parameter.Name) is not { } text)
            {
                continue;
            }

            var accepted = ReviewClaims(
                sidecar,
                $"Parameter '{parameter.Name}'",
                parameter.Name,
                text,
                FirstLocation(parameter.Locations),
                report);
            if (!accepted.IsEmpty)
            {
                claims[parameter.Name] = accepted;
            }
        }

        if (!method.ReturnsVoid &&
            DocumentationText.ReturnText(member) is { } returnText)
        {
            var accepted = ReviewClaims(
                sidecar,
                $"The return value of '{method.Name}'",
                DocumentationText.ReturnKey,
                returnText,
                FirstLocation(method.Locations),
                report);
            if (!accepted.IsEmpty)
            {
                claims[DocumentationText.ReturnKey] = accepted;
            }
        }

        return claims.ToImmutable();
    }

    // The accepted claims for one subject's text. Proposals and ambiguous entries are
    // reported as awaiting review. A claim accepted twice is kept once, so its bounds
    // are not reported twice.
    private static ImmutableArray<DocumentedClaim> ReviewClaims(
        ClaimReviewSidecar sidecar,
        string subject,
        string key,
        string text,
        Location location,
        Action<Diagnostic> report)
    {
        var accepted = ImmutableArray.CreateBuilder<DocumentedClaim>();
        foreach (var entry in sidecar.For(key, text))
        {
            switch (entry.Status)
            {
                case ReviewStatus.Accepted when entry.Claim is { } claim:
                    if (!accepted.Any(existing => existing.Kind == claim.Kind && existing.Lower == claim.Lower && existing.Upper == claim.Upper))
                    {
                        accepted.Add(claim);
                    }

                    break;
                case ReviewStatus.Proposed:
                    report(Diagnostic.Create(
                        DocumentedValidationDiagnosticDescriptors.ReviewRule,
                        location,
                        $"{subject} has a validation claim proposed from its documentation that awaits review: '{entry.SourceText}'"));
                    break;
                case ReviewStatus.Ambiguous:
                    report(Diagnostic.Create(
                        DocumentedValidationDiagnosticDescriptors.ReviewRule,
                        location,
                        $"{subject} has documentation the local model could not read as a validation claim: {entry.Reason}"));
                    break;
            }
        }

        return accepted.ToImmutable();
    }

    private static void AnalyzeMethod(
        Compilation compilation,
        IMethodSymbol method,
        bool documented,
        ImmutableDictionary<string, ImmutableArray<DocumentedClaim>> claims,
        ImmutableArray<HttpEntryRoute> routes,
        EffectiveContractSourceResolution resolution,
        OpenApiDocument? openApi,
        Action<Diagnostic> report,
        CancellationToken cancellationToken)
    {
        // Declarations are used only to compare reviewed claims. SP0063 and
        // OpenAPI still need runtime evidence when there are no claims.
        var declared = claims.IsEmpty ? null : new DeclaredValidationReader(compilation, method, resolution);
        var guards = RuntimeGuardReader.Read(compilation, method, cancellationToken);
        var isEntry = !routes.IsEmpty;
        var annotated = isEntry && HttpEntryCatalog.DataAnnotationsEnforced(compilation, method);
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None)
            {
                continue;
            }

            var parameterClaims = claims.TryGetValue(parameter.Name, out var found)
                ? found
                : ImmutableArray<DocumentedClaim>.Empty;
            var runtime = guards.TryGetValue(parameter, out var guard) ? guard : DeclaredValidation.None;
            var location = FirstLocation(parameter.Locations);
            if (isEntry)
            {
                // Required restates non-nullability, so it counts as evidence of the
                // entry but is not reported as undocumented validation. The bounds and
                // runtime guards are what SP0063 reports.
                var bounds = annotated
                    ? runtime.And(HttpEntryCatalog.DataAnnotationValidation(parameter.GetAttributes(), includeRequired: false))
                    : runtime;
                var evidence = runtime
                    .And(annotated ? HttpEntryCatalog.DeclaredFrameworkValidation(parameter) : DeclaredValidation.None)
                    .And(HttpEntryCatalog.IsRequestBound(parameter) ? RequiredFact : DeclaredValidation.None);
                if (!parameterClaims.IsEmpty)
                {
                    var declaredFacts = declared!.ForParameter(parameter);
                    var declaredBounds = !declaredFacts.Unknown && (declaredFacts.Lower is not null || declaredFacts.Upper is not null);
                    CompareClaims(
                        $"Parameter '{parameter.Name}'",
                        parameter.Type,
                        parameterClaims,
                        evidence,
                        location,
                        report,
                        EntryReasons(declaredBounds));
                }

                ReportUndocumented(parameter, parameterClaims, bounds, location, report);
                if (openApi is not null)
                {
                    CompareOpenApi(HttpEntryCatalog.RequestBinding(parameter), parameter.Type, routes, parameterClaims, evidence, openApi, DeclarationScope.Parameters, location, report);
                    if (HttpEntryCatalog.IsObjectParameter(parameter, method))
                    {
                        CompareObjectProperties(compilation, method, parameter, routes, openApi, annotated, FluentRules.None,
                            HttpEntryCatalog.ObjectParameterScope(method, parameter), report, cancellationToken);
                    }
                }
            }
            else
            {
                if (!parameterClaims.IsEmpty)
                {
                    CompareClaims(
                        $"Parameter '{parameter.Name}'",
                        parameter.Type,
                        parameterClaims,
                        declared!.ForParameter(parameter).And(runtime),
                        location,
                        report,
                        ParameterReasons);
                }

                if (documented)
                {
                    ReportUndocumented(parameter, parameterClaims, runtime, location, report);
                }
            }
        }

        if (documented &&
            !method.ReturnsVoid &&
            claims.TryGetValue(DocumentationText.ReturnKey, out var returnClaims))
        {
            CompareClaims(
                $"The return value of '{method.Name}'",
                method.ReturnType,
                returnClaims,
                declared!.ForReturn(),
                FirstLocation(method.Locations),
                report,
                ReturnReasons);
        }
    }

    // A property is validated by its DataAnnotations Range, which model binding
    // applies. Its documentation is compared only where a Range exists, so prose
    // about validation the analyzer cannot see produces no finding.
    private static void AnalyzeProperty(
        IPropertySymbol property,
        ClaimReviewSidecar sidecar,
        Action<Diagnostic> report,
        CancellationToken cancellationToken)
    {
        var range = HttpEntryCatalog.DataAnnotationValidation(HttpEntryCatalog.PropertyAnnotations(property), includeRequired: false);
        if (range.Unknown || !IntegralDomain.TryGet(property.Type, out var minimum, out var maximum))
        {
            return;
        }

        var subject = $"Property '{property.Name}'";
        var location = FirstLocation(property.Locations);
        var hasBounds = range.Lower is not null || range.Upper is not null;
        // Pending reviews can report even when the property has no bounds.
        if (!sidecar.IsEmpty &&
            property.GetDocumentationCommentXml(cancellationToken: cancellationToken) is { } documentation &&
            DocumentationText.DescriptionText(documentation) is { } text)
        {
            var claims = ReviewClaims(sidecar, subject, property.Name, text, location, report);
            var intervalClaims = claims.Where(static claim => claim.Kind == DocumentedClaimKind.Interval).ToImmutableArray();
            if (hasBounds && !intervalClaims.IsEmpty)
            {
                CompareInterval(subject, property.Type, intervalClaims, range, location, report, PropertyReasons);
                return;
            }
        }

        if (hasBounds)
        {
            var (lower, upper) = Admitted(range, minimum, maximum);
            if (lower <= upper && (lower > minimum || upper < maximum))
            {
                report(Diagnostic.Create(
                    DocumentedValidationDiagnosticDescriptors.UndocumentedRule,
                    location,
                    subject,
                    RangePhrase(lower, upper, minimum, maximum)));
            }
        }
    }

    private static void CompareClaims(
        string subject,
        ITypeSymbol type,
        ImmutableArray<DocumentedClaim> claims,
        DeclaredValidation evidence,
        Location location,
        Action<Diagnostic> report,
        Reasons reasons)
    {
        if (evidence.Unknown)
        {
            return;
        }

        var nonNullClaims = claims.Where(static claim => claim.Kind == DocumentedClaimKind.NonNull).ToImmutableArray();
        if (!nonNullClaims.IsEmpty && type.IsReferenceType && !evidence.NonNull)
        {
            report(Diagnostic.Create(
                DocumentedValidationDiagnosticDescriptors.MismatchRule,
                location,
                subject,
                JoinSentences(nonNullClaims),
                reasons.NonNullGap));
        }

        var intervalClaims = claims.Where(static claim => claim.Kind == DocumentedClaimKind.Interval).ToImmutableArray();
        if (!intervalClaims.IsEmpty)
        {
            CompareInterval(subject, type, intervalClaims, evidence, location, report, reasons);
        }
    }

    private static void CompareInterval(
        string subject,
        ITypeSymbol type,
        ImmutableArray<DocumentedClaim> intervalClaims,
        DeclaredValidation evidence,
        Location location,
        Action<Diagnostic> report,
        Reasons reasons)
    {
        // Contradictory prose such as "between 5 and 1" admits nothing to compare,
        // so it is not reported as a mismatch.
        if (evidence.Unknown || !IntegralDomain.TryGet(type, out var minimum, out var maximum) ||
            !TryDocumented(intervalClaims, minimum, maximum, out var documentedLower, out var documentedUpper))
        {
            return;
        }

        var (admittedLower, admittedUpper) = Admitted(evidence, minimum, maximum);
        if (admittedLower == documentedLower && admittedUpper == documentedUpper)
        {
            return;
        }

        var reason = evidence.Lower is null && evidence.Upper is null
            ? reasons.BoundsGap
            : reasons.AdmitsPrefix + RangePhrase(admittedLower, admittedUpper, minimum, maximum);
        report(Diagnostic.Create(
            DocumentedValidationDiagnosticDescriptors.MismatchRule,
            location,
            subject,
            JoinSentences(intervalClaims),
            reason));
    }

    // Whether a valid SharpProofSuppress on the method, or on an enclosing scope, suppresses its
    // documentation checks. The main pipeline reports an invalid suppression, so the reports made
    // here are discarded to avoid duplicates.
    private static bool Suppressed(IMethodSymbol method, Lazy<AnalyzerSession> session, CancellationToken cancellationToken)
    {
        // Only a scope that carries a SharpProofSuppress attribute can suppress, so the policy and its
        // session are needed only for those.
        if (!CompilerMethodScopes.Enumerate(method).Any(static scope =>
                scope.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == "SharpProofSuppressAttribute")))
        {
            return false;
        }

        return SharpProofControlAttributePolicy.ValidateAndShouldSuppress(method, session.Value, static _ => { }, cancellationToken);
    }

    // A property is suppressed by the suppression on its accessor, which covers the property too.
    private static bool SuppressedProperty(IPropertySymbol property, Lazy<AnalyzerSession> session, CancellationToken cancellationToken)
    {
        var accessor = property.GetMethod ?? property.SetMethod;
        return accessor is not null && Suppressed(accessor, session, cancellationToken);
    }

    // Reports what the runtime checks or DataAnnotations bounds enforce that the
    // documentation does not state. Declared contracts are not included here,
    // because a caller precondition is not runtime behavior of the method.
    private static void ReportUndocumented(
        IParameterSymbol parameter,
        ImmutableArray<DocumentedClaim> claims,
        DeclaredValidation explicitFacts,
        Location location,
        Action<Diagnostic> report)
    {
        if (explicitFacts.Unknown)
        {
            return;
        }

        var subject = $"Parameter '{parameter.Name}'";
        if (explicitFacts.NonNull && parameter.Type.IsReferenceType && !claims.Any(static claim => claim.Kind == DocumentedClaimKind.NonNull))
        {
            report(Diagnostic.Create(
                DocumentedValidationDiagnosticDescriptors.UndocumentedRule,
                location,
                subject,
                "non-null values"));
        }

        if (!IntegralDomain.TryGet(parameter.Type, out var minimum, out var maximum) ||
            (explicitFacts.Lower is null && explicitFacts.Upper is null) ||
            claims.Any(static claim => claim.Kind == DocumentedClaimKind.Interval))
        {
            return;
        }

        var (lower, upper) = Admitted(explicitFacts, minimum, maximum);
        if (lower <= upper && (lower > minimum || upper < maximum))
        {
            report(Diagnostic.Create(
                DocumentedValidationDiagnosticDescriptors.UndocumentedRule,
                location,
                subject,
                RangePhrase(lower, upper, minimum, maximum)));
        }
    }

    // Compares the OpenAPI constraints for each route the handler serves with the
    // runtime evidence and with the documented claims.
    private static void CompareOpenApi(
        (string Name, string? Source) binding,
        ITypeSymbol parameterType,
        ImmutableArray<HttpEntryRoute> routes,
        ImmutableArray<DocumentedClaim> claims,
        DeclaredValidation evidence,
        OpenApiDocument openApi,
        DeclarationScope scope,
        Location location,
        Action<Diagnostic> report)
    {
        foreach (var (route, declaration) in DeclaredSchemas(routes, openApi, binding, scope))
        {
            var schema = declaration.Schema;
            // A versioned API has one document per version, and a finding names the one it is about.
            var source = openApi.DocumentCount > 1 ? " in " + declaration.Document : string.Empty;
            var target = declaration.Location switch
            {
                DeclarationLocation.RequestBody => "in the request body of ",
                DeclarationLocation.RequestBodyElement => "in the request body elements of ",
                _ => "of "
            };
            var operation = route.Verb + " " + route.Route;
            var name = binding.Name;
            if (!schema.Unknown && IntegralDomain.TryGet(parameterType, out var minimum, out var maximum))
            {
                var declaredLower = Math.Max(schema.Minimum ?? minimum, minimum);
                var declaredUpper = Math.Min(schema.Maximum ?? maximum, maximum);
                if (!evidence.Unknown)
                {
                    var (admittedLower, admittedUpper) = Admitted(evidence, minimum, maximum);
                    if (admittedLower != declaredLower || admittedUpper != declaredUpper)
                    {
                        report(Diagnostic.Create(
                            DocumentedValidationDiagnosticDescriptors.OpenApiRule,
                            location,
                            $"OpenAPI declares {RangePhrase(declaredLower, declaredUpper, minimum, maximum)} for '{name}' {target}{operation}, but the HTTP entry admits {RangePhrase(admittedLower, admittedUpper, minimum, maximum)}{source}"));
                    }
                }

                var intervalClaims = claims.Where(static claim => claim.Kind == DocumentedClaimKind.Interval).ToImmutableArray();
                if (TryDocumented(intervalClaims, minimum, maximum, out var documentedLower, out var documentedUpper) &&
                    (documentedLower != declaredLower || documentedUpper != declaredUpper))
                {
                    report(Diagnostic.Create(
                        DocumentedValidationDiagnosticDescriptors.OpenApiRule,
                        location,
                        $"OpenAPI declares {RangePhrase(declaredLower, declaredUpper, minimum, maximum)} for '{name}' {target}{operation}, but its XML documentation says {RangePhrase(documentedLower, documentedUpper, minimum, maximum)}{source}"));
                }
            }

            if (schema.Nullable && parameterType.IsReferenceType)
            {
                if (!evidence.Unknown && evidence.NonNull)
                {
                    report(Diagnostic.Create(
                        DocumentedValidationDiagnosticDescriptors.OpenApiRule,
                        location,
                        $"OpenAPI declares '{name}' {target}{operation} nullable, but the HTTP entry rejects null{source}"));
                }

                if (claims.Any(static claim => claim.Kind == DocumentedClaimKind.NonNull))
                {
                    report(Diagnostic.Create(
                        DocumentedValidationDiagnosticDescriptors.OpenApiRule,
                        location,
                        $"OpenAPI declares '{name}' {target}{operation} nullable, but its XML documentation says it is non-null{source}"));
                }
            }
        }
    }

    // The declarations of the parameter across the routes, each with its route and the name of
    // the document that declares it, in the scope the caller compares.
    private static ImmutableArray<(HttpEntryRoute Route, NamedSchema Declaration)> DeclaredSchemas(
        ImmutableArray<HttpEntryRoute> routes,
        OpenApiDocument openApi,
        (string Name, string? Source) binding,
        DeclarationScope scope)
    {
        var declared = ImmutableArray.CreateBuilder<(HttpEntryRoute Route, NamedSchema Declaration)>();
        foreach (var route in routes)
        {
            foreach (var declaration in openApi.Declarations(route.Verb, route.Route, binding.Name, scope, binding.Source))
            {
                declared.Add((route, declaration));
            }
        }

        return declared.ToImmutable();
    }

    private static bool TryDocumented(
        ImmutableArray<DocumentedClaim> intervalClaims,
        long minimum,
        long maximum,
        out long lower,
        out long upper)
    {
        lower = minimum;
        upper = maximum;
        foreach (var claim in intervalClaims)
        {
            lower = Math.Max(lower, claim.Lower ?? minimum);
            upper = Math.Min(upper, claim.Upper ?? maximum);
        }

        return !intervalClaims.IsEmpty && lower <= upper;
    }

    private static (long Lower, long Upper) Admitted(DeclaredValidation facts, long minimum, long maximum)
    {
        return (Math.Max(facts.Lower ?? minimum, minimum), Math.Min(facts.Upper ?? maximum, maximum));
    }

    // How a closed interval reads in a diagnostic: "1 through 100", "at least 1",
    // "at most 100", or "no bound" when neither side is narrower than the type.
    internal static string RangePhrase(long lower, long upper, long minimum, long maximum)
    {
        var lowerBounded = lower > minimum;
        var upperBounded = upper < maximum;
        if (lowerBounded && upperBounded)
        {
            return Number(lower) + " through " + Number(upper);
        }

        if (lowerBounded)
        {
            return "at least " + Number(lower);
        }

        return upperBounded ? "at most " + Number(upper) : "no bound";
    }

    private static string Number(long value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static Reasons EntryReasons(bool declaredBounds)
    {
        return new Reasons(
            "no runtime guard, DataAnnotation, or framework requirement makes it non-null on this HTTP entry",
            "no runtime guard or DataAnnotation bounds it on this HTTP entry" +
                (declaredBounds ? "; a declared contract checks only in-program callers" : string.Empty),
            "the HTTP entry admits ");
    }

    private sealed class Reasons
    {
        public Reasons(string nonNullGap, string boundsGap, string admitsPrefix)
        {
            NonNullGap = RepositoryParameterGuard.NotNull(nonNullGap, nameof(nonNullGap));
            BoundsGap = RepositoryParameterGuard.NotNull(boundsGap, nameof(boundsGap));
            AdmitsPrefix = RepositoryParameterGuard.NotNull(admitsPrefix, nameof(admitsPrefix));
        }

        public string NonNullGap { get; }

        public string BoundsGap { get; }

        public string AdmitsPrefix { get; }
    }

    private static string JoinSentences(ImmutableArray<DocumentedClaim> claims)
    {
        return string.Join("; ", claims.Select(static claim => claim.Sentence));
    }

    private static bool IsCandidate(IMethodSymbol method)
    {
        return method.MethodKind == MethodKind.Ordinary &&
            !method.IsOverride &&
            !method.IsVirtual &&
            !method.IsAbstract &&
            !method.IsPartialDefinition &&
            method.PartialImplementationPart is null &&
            method.ExplicitInterfaceImplementations.IsEmpty &&
            method.ContainingType.TypeKind != TypeKind.Interface &&
            !method.DeclaringSyntaxReferences.IsDefaultOrEmpty;
    }

    private static Location FirstLocation(ImmutableArray<Location> locations)
    {
        return locations.IsDefaultOrEmpty ? Location.None : locations[0];
    }
}
