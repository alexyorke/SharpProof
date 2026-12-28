using System.Text.RegularExpressions;

namespace SharpProof.Analyzer;

// One HTTP method and route through which a handler is reachable.
internal sealed class HttpEntryRoute
{
    public HttpEntryRoute(string verb, string route)
    {
        Verb = RepositoryParameterGuard.NotNull(verb, nameof(verb));
        Route = RepositoryParameterGuard.NotNull(route, nameof(route));
    }

    public string Verb { get; }

    public string Route { get; }
}

// Finds the ASP.NET Core handlers a compilation exposes: method groups passed to
// Map{Get,Post,Put,Delete,Patch}, lambda handlers and controller actions.
// Leave out registrations whose route or handler cannot be resolved.
internal static class HttpEntryCatalog
{
    // Nested MapGroup and declaration hops followed before a route is left out.
    private const int MaximumRouteGroupDepth = 16;

    private static readonly Regex RouteParameter = new(
        @"\{\*{0,2}([^{}:?=*]+)(?:[:?=](?:[^{}]|\{\{|\}\})*)?\}",
        RegexOptions.CultureInvariant);
    private static readonly Regex MvcToken = new(
        @"\[\[|\]\]|\[(controller|action)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static ImmutableDictionary<IMethodSymbol, ImmutableArray<HttpEntryRoute>> Collect(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        var routes = ImmutableDictionary.CreateBuilder<IMethodSymbol, ImmutableArray<HttpEntryRoute>>(SymbolEqualityComparer.Default);
        // Only FastEndpoints handlers need the application-wide configuration.
        // Resolve it once, even when the startup call lives in a later tree.
        var configuration = new Lazy<(EndpointRoutePrefix Prefix, EndpointVersioning Versioning)>(() =>
        {
            var call = UseFastEndpointsCall(compilation, cancellationToken);
            return (GlobalFastEndpointsPrefix(call, cancellationToken), GlobalFastEndpointsVersioning(call, cancellationToken));
        });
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
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax invocation when MinimalApiVerb(InvokedName(invocation)) is { } verb:
                        if (MinimalApiRegistration(model, invocation, verb, cancellationToken) is { } registration)
                        {
                            Add(routes, registration.Handler, registration.Route);
                        }
                        break;

                    case MethodDeclarationSyntax declaration when HasMethodOrParameterAttributes(declaration):
                        if (model.GetDeclaredSymbol(declaration, cancellationToken) is { } method)
                        {
                            foreach (var route in ControllerRoutes(method))
                            {
                                Add(routes, method, route);
                            }

                            foreach (var route in AzureFunctionRoutes(method))
                            {
                                Add(routes, method, route);
                            }
                        }
                        break;

                    case ClassDeclarationSyntax { BaseList: not null } declaration:
                        if (model.GetDeclaredSymbol(declaration, cancellationToken) is { } endpoint &&
                            IsEndpointClass(endpoint) &&
                            endpoint.GetMembers("HandleAsync").OfType<IMethodSymbol>().FirstOrDefault(IsEndpointHandler) is { } handler)
                        {
                            var (prefix, versioning) = configuration.Value;
                            foreach (var route in FastEndpointRoutes(model, declaration, prefix, versioning, cancellationToken))
                            {
                                Add(routes, handler, route);
                            }
                        }
                        break;
                }
            }
        }

        return routes.ToImmutable();
    }

    private static string? InvokedName(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => null
        };
    }

    private static bool HasMethodOrParameterAttributes(MethodDeclarationSyntax declaration)
    {
        if (declaration.AttributeLists.Count > 0)
        {
            return true;
        }
        var parameters = declaration.ParameterList.Parameters;
        for (var index = 0; index < parameters.Count; index++)
        {
            if (parameters[index].AttributeLists.Count > 0)
            {
                return true;
            }
        }
        return false;
    }

    // The route template as OpenAPI names a path: a leading slash, no trailing
    // slash, and no constraint or optional marker inside a parameter.
    internal static string NormalizeRoute(string route)
    {
        route = RepositoryParameterGuard.NotNull(route, nameof(route));
        var trimmed = route.Trim('/');
        var normalized = RouteParameter.Replace(trimmed, "{$1}");
        return normalized.Length == 0 ? "/" : "/" + normalized;
    }

    // Parameters the framework supplies from services or the request object are
    // not validated against a required value, so they are not treated as required.
    internal static bool IsRequestBound(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        if (!parameter.Type.IsReferenceType ||
            parameter.NullableAnnotation != NullableAnnotation.NotAnnotated ||
            parameter.Type.ContainingNamespace is { } typeNamespace &&
                NamespaceNames.Of(typeNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
        {
            return false;
        }

        return !parameter.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.Name is "FromServicesAttribute" or "FromKeyedServicesAttribute" or "AsParametersAttribute");
    }

    // Whether the framework that serves a handler validates DataAnnotations on its parameters and
    // request properties by default. An ASP.NET Core controller does under [ApiController]. A minimal
    // API does once AddValidation is called. ASP.NET Web API 2 controllers and Azure Functions never
    // do, so their annotations say nothing about what the entry admits. A FastEndpoints endpoint is
    // decided by DataAnnotationsEnforcedByFastEndpoints.
    internal static bool DataAnnotationsEnforced(Compilation compilation, IMethodSymbol handler)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        handler = RepositoryParameterGuard.NotNull(handler, nameof(handler));
        if (handler.Parameters.Any(static parameter =>
                parameter.GetAttributes().Any(static attribute => IsHttpTrigger(attribute.AttributeClass))))
        {
            return false;
        }

        return IsControllerAction(handler)
            ? HasApiControllerAttribute(handler.ContainingType)
            : ValidationRegistered(compilation);
    }

    // FastEndpoints runs an endpoint's FluentValidation validator instead of its DataAnnotations when
    // the request type has one. Otherwise it runs the DataAnnotations only when the validation
    // options enable them.
    internal static bool DataAnnotationsEnforcedByFastEndpoints(Compilation compilation, FluentRules rules)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        rules = RepositoryParameterGuard.NotNull(rules, nameof(rules));
        return !rules.Present && DataAnnotationsSupportEnabled(compilation);
    }

    // ControllerRoutes also recognizes MVC actions on controllers without
    // a framework base class. Use the same verb attributes for binding.
    private static bool IsControllerAction(IMethodSymbol handler, bool coreOnly = false)
    {
        for (var current = handler.ContainingType; current is not null; current = current.BaseType)
        {
            var name = NamespaceNames.Of(current.ContainingNamespace);
            if (coreOnly ? name.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal) : IsControllerNamespace(name))
            {
                return true;
            }
        }

        return handler.GetAttributes().Any(static attribute => attribute.AttributeClass is { } type &&
            ControllerVerb(type) != null && NamespaceNames.Of(type.ContainingNamespace) == "Microsoft.AspNetCore.Mvc");
    }

    // Web API 2 binds complex objects from the body. ASP.NET Core MVC only
    // infers a body on an API controller without property binding metadata.
    internal static DeclarationScope ObjectParameterScope(IMethodSymbol handler, IParameterSymbol parameter)
    {
        handler = RepositoryParameterGuard.NotNull(handler, nameof(handler));
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        if (parameter.GetAttributes().Any(static attribute => attribute.AttributeClass is { Name: "FromUriAttribute" } binding &&
            NamespaceNames.Of(binding.ContainingNamespace) == "System.Web.Http"))
        { return DeclarationScope.Parameters; }
        if (!IsControllerAction(handler, coreOnly: true) ||
            parameter.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == "FromBodyAttribute"))
        { return DeclarationScope.Body; }
        if (!HasApiControllerAttribute(handler.ContainingType) || IsMvcQueryParameter(parameter))
        { return DeclarationScope.Parameters; }
        if (RequestProperties(parameter.Type).Any(static property =>
            PropertyAnnotations(property).Any(static attr => attr.AttributeClass is { } binding &&
                binding.Name is "FromQueryAttribute" or "FromRouteAttribute" or "FromHeaderAttribute" or "FromFormAttribute" &&
                NamespaceNames.Of(binding.ContainingNamespace) == "Microsoft.AspNetCore.Mvc")))
        { return DeclarationScope.Parameters; }
        return DeclarationScope.Body;
    }

    // A derived public property can override or hide a member of the
    // same name. Only the visible property participates in model binding.
    internal static ImmutableArray<IPropertySymbol> RequestProperties(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        var properties = ImmutableArray.CreateBuilder<IPropertySymbol>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (!member.IsStatic && !member.IsIndexer && member.DeclaredAccessibility == Accessibility.Public &&
                    names.Add(member.Name))
                { properties.Add(member); }
            }
        }
        return properties.ToImmutable();
    }

    // The binding and validation attributes we recognize are inherited, single-use annotations. An override
    // replaces an annotation of the same type and inherits the others.
    internal static ImmutableArray<AttributeData> PropertyAnnotations(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.OverriddenProperty == null)
        { return property.GetAttributes(); }
        var annotations = ImmutableArray.CreateBuilder<AttributeData>();
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        for (var current = property; current != null; current = current.OverriddenProperty)
        {
            foreach (var attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass is { } type && seen.Add(type))
                { annotations.Add(attribute); }
            }
        }
        return annotations.ToImmutable();
    }
    private static bool HasApiControllerAttribute(INamedTypeSymbol type)
    {
        static bool IsApiController(AttributeData attribute)
        {
            return attribute.AttributeClass is { Name: "ApiControllerAttribute" } attributeClass &&
                NamespaceNames.Of(attributeClass.ContainingNamespace) == "Microsoft.AspNetCore.Mvc";
        }
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetAttributes().Any(IsApiController))
            {
                return true;
            }
        }

        return type.ContainingAssembly.GetAttributes().Any(IsApiController);
    }

    // Per compilation, whether the framework switches a handler's validation depends on are set. They
    // are read once, from the compilation's syntax.
    private static readonly ConditionalWeakTable<Compilation, StrongBox<bool>> ValidationRegistrations = new();

    private static readonly ConditionalWeakTable<Compilation, StrongBox<bool>> DataAnnotationsSwitches = new();

    private static bool ValidationRegistered(Compilation compilation)
    {
        return ValidationRegistrations.GetValue(compilation, static c => new StrongBox<bool>(CallsAddValidation(c))).Value;
    }

    private static bool DataAnnotationsSupportEnabled(Compilation compilation)
    {
        return DataAnnotationsSwitches.GetValue(compilation, static c => new StrongBox<bool>(SetsDataAnnotationsSupport(c))).Value;
    }

    // Whether the compilation calls a Microsoft extension named AddValidation, which registers minimal
    // API validation.
    private static bool CallsAddValidation(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var calls = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(static call => InvokedName(call) == "AddValidation")
                .ToImmutableArray();
            if (calls.IsEmpty || !AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) || model is null)
            {
                continue;
            }

            foreach (var call in calls)
            {
                if (model.GetOperation(call) is IInvocationOperation { TargetMethod: { IsExtensionMethod: true } method } &&
                    NamespaceNames.Of(method.ContainingNamespace) == "Microsoft.Extensions.DependencyInjection")
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Whether the compilation sets EnableDataAnnotationsSupport to true, which FastEndpoints reads from
    // its validation options. A setting of false alone leaves the DataAnnotations off.
    private static bool SetsDataAnnotationsSupport(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            foreach (var assignment in tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                var name = assignment.Left switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => null,
                };
                if (name == "EnableDataAnnotationsSupport" && assignment.Right.IsKind(SyntaxKind.TrueLiteralExpression))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // The DataAnnotations Range and Required a handler parameter declares. A caller counts them as
    // evidence only where DataAnnotationsEnforced or DataAnnotationsEnforcedByFastEndpoints holds.
    internal static DeclaredValidation DeclaredFrameworkValidation(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return DataAnnotationValidation(parameter.GetAttributes(), includeRequired: true);
    }

    // The DataAnnotations Range, and Required when requested, that a symbol declares.
    // Required restates non-nullability for a reference type, which a caller of a
    // documentation check may want to separate from a bound.
    internal static DeclaredValidation DataAnnotationValidation(ImmutableArray<AttributeData> attributes, bool includeRequired)
    {
        RepositoryParameterGuard.RequireInitialized(attributes.IsDefault, nameof(attributes), "Array must be initialized.");
        var facts = DeclaredValidation.None;
        foreach (var attribute in attributes)
        {
            var attributeClass = attribute.AttributeClass;
            if (attributeClass is null ||
                NamespaceNames.Of(attributeClass.ContainingNamespace) != "System.ComponentModel.DataAnnotations")
            {
                continue;
            }

            if (attributeClass.Name == "RangeAttribute")
            {
                var arguments = attribute.ConstructorArguments;
                facts = arguments.Length == 2 &&
                    arguments[0].Kind == TypedConstantKind.Primitive && arguments[1].Kind == TypedConstantKind.Primitive &&
                    TryIntegral(arguments[0].Value, out var minimum) &&
                    TryIntegral(arguments[1].Value, out var maximum)
                        ? facts.And(new(false, minimum, maximum, false))
                        : facts.And(DeclaredValidation.Opaque);
            }
            else if (includeRequired && attributeClass.Name == "RequiredAttribute")
            {
                facts = facts.And(new(true, null, null, false));
            }
        }

        return facts;
    }

    private static bool TryIntegral(object? value, out long result)
    {
        result = 0;
        switch (value)
        {
            case sbyte or byte or short or ushort or int or uint or long:
                result = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    private static void Add(
        ImmutableDictionary<IMethodSymbol, ImmutableArray<HttpEntryRoute>>.Builder routes,
        IMethodSymbol method,
        HttpEntryRoute route)
    {
        routes[method] = routes.TryGetValue(method, out var existing)
            ? existing.Add(route)
            : ImmutableArray.Create(route);
    }

    private static (IMethodSymbol Handler, HttpEntryRoute Route)? MinimalApiRegistration(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        string verb,
        CancellationToken cancellationToken)
    {
        if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol map ||
            !NamespaceNames.Of(map.ContainingNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
        {
            return null;
        }

        if (model.GetOperation(invocation, cancellationToken) is not IInvocationOperation operation ||
            AnalyzerSyntaxHelpers.FirstTwoArguments(operation) is not ({ Syntax: ArgumentSyntax route }, { } target) ||
            model.GetConstantValue(route.Expression, cancellationToken).Value is not string pattern ||
            HandlerSymbol(target.Value) is not { } handler)
        {
            return null;
        }

        var receiver = RouteReceiver(invocation, operation);
        if (RoutePrefix(model, receiver, depth: 0, cancellationToken) is not { } prefix)
        {
            return null;
        }

        return (handler, new HttpEntryRoute(verb, NormalizeRoute(JoinRoute(prefix, pattern))));
    }

    private static ExpressionSyntax? RouteReceiver(InvocationExpressionSyntax invocation, IInvocationOperation operation)
    {
        if (operation.TargetMethod.IsExtensionMethod &&
            operation.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 0)
                is { IsImplicit: false, Syntax: ArgumentSyntax builder })
        {
            return builder.Expression;
        }

        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Expression,
            MemberBindingExpressionSyntax => invocation.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            _ => null
        };
    }

    // Only the target of a delegate runs per request. In particular, an
    // invocation producing a delegate is a factory that runs at startup.
    private static IMethodSymbol? HandlerSymbol(IOperation value)
    {
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        { value = conversion.Operand; }
        if (value is IDelegateCreationOperation creation)
        { value = creation.Target; }
        return value switch
        {
            IMethodReferenceOperation { Method.MethodKind: MethodKind.Ordinary } reference => reference.Method,
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            _ => null
        };
    }

    // The route prefix a route builder carries from the MapGroup calls that made it.
    // A receiver that is the application, or a value with no MapGroup in its
    // declaration, contributes no prefix. A declaration this resolver cannot follow
    // yields null, so its routes are left out instead of compared at the wrong path.
    private static string? RoutePrefix(
        SemanticModel model,
        ExpressionSyntax? receiver,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > MaximumRouteGroupDepth)
        {
            return null;
        }

        switch (receiver)
        {
            case null:
                return string.Empty;
            case ParenthesizedExpressionSyntax parentheses:
                return RoutePrefix(model, parentheses.Expression, depth + 1, cancellationToken);
            case PostfixUnaryExpressionSyntax suppression when suppression.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return RoutePrefix(model, suppression.Operand, depth + 1, cancellationToken);
            case InvocationExpressionSyntax call when model.GetOperation(call, cancellationToken) is IInvocationOperation operation &&
                RouteReceiver(call, operation) is { } builder:
                var parent = RoutePrefix(model, builder, depth + 1, cancellationToken);
                if (parent is null)
                {
                    return null;
                }

                if (operation.TargetMethod is { Name: "MapGroup" } group &&
                    NamespaceNames.Of(group.ContainingNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
                {
                    return AnalyzerSyntaxHelpers.FirstTwoArguments(operation).First?.Value.ConstantValue
                            is { HasValue: true, Value: string pattern }
                            ? JoinRoute(parent, pattern)
                            : null;
                }

                // A fluent call such as HasApiVersion returns the same group.
                return parent;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                var declaration = DeclaringInitializer(model, receiver, cancellationToken, out var uncertain);
                if (uncertain)
                { return null; }
                if (declaration is null)
                {
                    return string.Empty;
                }

                // A route group field can be initialized in a different file.
                if (declaration.SyntaxTree != model.SyntaxTree)
                {
                    if (!AnalyzedTrees.TryGetSemanticModel(model.Compilation, declaration.SyntaxTree, out var owner) || owner is null)
                    {
                        return null;
                    }

                    model = owner;
                }

                return RoutePrefix(model, declaration, depth + 1, cancellationToken);
            // A value created in place, such as the application object, is a root.
            case ObjectCreationExpressionSyntax:
                return string.Empty;
            default:
                return null;
        }
    }

    // The initializer of the local or field a name refers to, when it has one.
    private static ExpressionSyntax? DeclaringInitializer(
        SemanticModel model,
        ExpressionSyntax name,
        CancellationToken cancellationToken,
        out bool uncertain)
    {
        uncertain = false;
        var symbol = model.GetSymbolInfo(name, cancellationToken).Symbol;
        foreach (var reference in symbol?.DeclaringSyntaxReferences ?? ImmutableArray<SyntaxReference>.Empty)
        {
            var syntax = reference.GetSyntax(cancellationToken);
            if (syntax is SingleVariableDesignationSyntax)
            {
                // Out and deconstructed locals can already be route groups.
                // No initializer establishes an empty route prefix.
                uncertain = true;
                return null;
            }
            if (syntax is VariableDeclaratorSyntax variable)
            {
                var value = variable.Initializer?.Value;
                // Follow straight-line reassignments before the registration.
                // A conditional write or ref escape makes the prefix uncertain.
                if (symbol is ILocalSymbol && variable.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>() is { } local)
                {
                    var scope = local.Parent is GlobalStatementSyntax top ? top.Parent! : local.Parent!;
                    // Enter blocks on the way to this use. Treat earlier control
                    // flow as a unit so an optional write cannot become definite.
                    foreach (var statement in scope.DescendantNodes(node => node.Span.Contains(name.Span) ||
                        node is GlobalStatementSyntax).OfType<StatementSyntax>())
                    {
                        // The condition executes before either branch. A write on
                        // just one side of && or || cannot establish the prefix.
                        if (statement is IfStatementSyntax branch && branch.Span.Contains(name.Span) &&
                            branch.Condition.Span.End <= name.SpanStart && model.AnalyzeDataFlow(branch.Condition) is { } flow &&
                            flow.WrittenInside.Contains(symbol, SymbolEqualityComparer.Default))
                        {
                            var writes = branch.Condition.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                                .Where(write => write.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                                    SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(write.Left, cancellationToken).Symbol, symbol)).ToArray();
                            if (writes.Length != 1 || !flow.AlwaysAssigned.Contains(symbol, SymbolEqualityComparer.Default) ||
                                branch.Condition.DescendantNodes().OfType<ArgumentSyntax>().Any(argument =>
                                    argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword &&
                                    SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(argument.Expression, cancellationToken).Symbol, symbol)))
                            {
                                uncertain = true;
                                return null;
                            }
                            value = writes[0].Right;
                            continue;
                        }
                        if (statement.Parent is not (BlockSyntax or GlobalStatementSyntax or SwitchSectionSyntax) ||
                            statement.SpanStart <= local.SpanStart || statement.Span.End > name.SpanStart ||
                            !statement.DescendantNodes().Any(static node => node is AssignmentExpressionSyntax or RefExpressionSyntax or
                                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword or (int)SyntaxKind.RefKeyword }))
                        { continue; }
                        if (statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment } &&
                            assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol, symbol))
                        { value = assignment.Right; }
                        else if (model.AnalyzeDataFlow(statement)?.WrittenInside.Contains(symbol, SymbolEqualityComparer.Default) == true)
                        {
                            uncertain = true;
                            return null;
                        }
                    }
                }
                return value;
            }
        }

        return null;
    }

    private static string JoinRoute(string prefix, string pattern)
    {
        return string.Join("/", new[] { prefix.Trim('/'), pattern.Trim('/') }.Where(static part => part.Length > 0));
    }

    private static string? MinimalApiVerb(string? name)
    {
        return name switch
        {
            "MapGet" => "GET",
            "MapPost" => "POST",
            "MapPut" => "PUT",
            "MapDelete" => "DELETE",
            "MapPatch" => "PATCH",
            _ => null
        };
    }

    private static ImmutableArray<HttpEntryRoute> ControllerRoutes(IMethodSymbol method)
    {
        // Most attributed methods are not controller actions. Avoid expanding
        // route prefixes, action names and templates until a verb is present.
        var attributes = method.GetAttributes();
        if (!attributes.Any(static attribute => ControllerVerb(attribute.AttributeClass) is not null))
        {
            return [];
        }

        // Every method is declared in a type.
        var type = method.ContainingType!;

        // ASP.NET Web API 2 names the class template RoutePrefix; ASP.NET Core uses Route.
        var prefixes = AttributeTemplates(type, "RouteAttribute").Concat(AttributeTemplates(type, "RoutePrefixAttribute"))
            .DefaultIfEmpty(string.Empty).ToArray();
        var controllerName = type.Name.EndsWith("Controller", StringComparison.Ordinal)
            ? type.Name.Substring(0, type.Name.Length - "Controller".Length)
            : type.Name;
        var actionName = AttributeTemplates(method, "ActionNameAttribute").FirstOrDefault() ??
            (method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name.Substring(0, method.Name.Length - 5) : method.Name);
        var routes = ImmutableArray.CreateBuilder<HttpEntryRoute>();
        foreach (var attribute in attributes)
        {
            var verb = ControllerVerb(attribute.AttributeClass);
            if (verb is null)
            {
                continue;
            }

            var template = attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: string text }
                ? text
                : string.Empty;

            // A verb without its own template applies to every action route.
            var templates = template.Length == 0
                ? AttributeTemplates(method, "RouteAttribute").DefaultIfEmpty(string.Empty)
                : new[] { template };
            foreach (var action in templates)
            {
                var absolute = action.StartsWith("/", StringComparison.Ordinal) || action.StartsWith("~/", StringComparison.Ordinal);
                foreach (var prefix in prefixes)
                {
                    var combined = absolute ? action.TrimStart('~') : JoinRoute(prefix, action);
                    var expanded = MvcToken.Replace(combined, match => match.Value.Length == 2
                        ? match.Value.Substring(0, 1)
                        : match.Groups[1].Value.Equals("controller", StringComparison.OrdinalIgnoreCase) ? controllerName : actionName);
                    routes.Add(new HttpEntryRoute(verb, NormalizeRoute(expanded)));
                    if (absolute)
                    { break; }
                }
            }
        }

        return routes.GroupBy(static route => OpenApiDocument.Key(route.Verb, route.Route), StringComparer.Ordinal)
            .Select(static group => group.First()).ToImmutableArray();
    }

    private static IEnumerable<string> AttributeTemplates(ISymbol symbol, string attributeName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass is { } type && type.Name == attributeName &&
                NamespaceNames.Of(type.ContainingNamespace) is "Microsoft.AspNetCore.Mvc" or "System.Web.Http" &&
                attribute.ConstructorArguments.Length > 0 &&
                attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: string template })
            {
                yield return template;
            }
        }
    }

    // ASP.NET Core MVC and ASP.NET Web API 2 declare the same verb and route attributes
    // in different namespaces.
    private static bool IsControllerNamespace(string name)
    {
        return name.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal) ||
            name.StartsWith("System.Web.Http", StringComparison.Ordinal);
    }

    // An Azure Functions HTTP trigger names the route and methods on a function parameter.
    // The host serves a route under the default "api" prefix as well, so both are read; an
    // OpenAPI document that declares neither path compares nothing.
    private static ImmutableArray<HttpEntryRoute> AzureFunctionRoutes(IMethodSymbol method)
    {
        ImmutableArray<HttpEntryRoute>.Builder? routes = null;
        foreach (var parameter in method.Parameters)
        {
            foreach (var attribute in parameter.GetAttributes())
            {
                if (!IsHttpTrigger(attribute.AttributeClass) ||
                    NamedString(attribute, "Route") is not { } template)
                {
                    continue;
                }

                var declared = NormalizeRoute(template);
                var prefixed = NormalizeRoute("api/" + template.Trim('/'));
                foreach (var verb in TriggerMethods(attribute))
                {
                    routes ??= ImmutableArray.CreateBuilder<HttpEntryRoute>();
                    routes.Add(new HttpEntryRoute(verb, declared));
                    if (prefixed != declared)
                    {
                        routes.Add(new HttpEntryRoute(verb, prefixed));
                    }
                }
            }
        }

        return routes?.ToImmutable() ?? [];
    }

    private static bool IsHttpTrigger(INamedTypeSymbol? attributeClass)
    {
        return attributeClass is not null &&
            attributeClass.Name == "HttpTriggerAttribute" &&
            NamespaceNames.Of(attributeClass.ContainingNamespace).StartsWith("Microsoft.Azure", StringComparison.Ordinal);
    }

    // The methods an HTTP trigger accepts, named after its authorization level. A trigger
    // with no named methods accepts every method, which has no single OpenAPI operation,
    // so it contributes no route.
    private static ImmutableArray<string> TriggerMethods(AttributeData attribute)
    {
        var verbs = ImmutableArray.CreateBuilder<string>();
        foreach (var argument in attribute.ConstructorArguments)
        {
            if (argument.Kind == TypedConstantKind.Array)
            {
                foreach (var element in argument.IsNull ? [] : argument.Values)
                {
                    if (element is { Kind: TypedConstantKind.Primitive, Value: string verb })
                    {
                        verbs.Add(verb.ToUpperInvariant());
                    }
                }
            }
            else if (argument.Value is string single)
            {
                verbs.Add(single.ToUpperInvariant());
            }
        }

        return verbs.ToImmutable();
    }

    private static string? NamedString(AttributeData attribute, string name)
    {
        return attribute.NamedArguments.Where(argument => argument.Key == name)
            .Select(static argument => argument.Value is { Kind: TypedConstantKind.Primitive, Value: string text } ? text : null)
            .FirstOrDefault(static text => text is not null);
    }

    internal static (string Name, string? Source) RequestBinding(ISymbol symbol, IParameterSymbol? parent = null)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var attributes = symbol is IPropertySymbol property ? PropertyAnnotations(property) : symbol.GetAttributes();
        var prefix = string.Empty;
        string? inherited = null;
        if (parent?.GetAttributes().FirstOrDefault(IsMvcQueryBinding) is { } query)
        {
            inherited = "query";
            if (NamedString(query, "Name") is { Length: > 0 } modelName)
            { prefix = modelName + "."; }
        }
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeClass is { } binding && NamespaceNames.Of(binding.ContainingNamespace) == "Microsoft.AspNetCore.Mvc")
            {
                var source = binding.Name switch
                {
                    "FromRouteAttribute" => "path",
                    "FromQueryAttribute" => "query",
                    "FromHeaderAttribute" => "header",
                    "FromBodyAttribute" or "FromServicesAttribute" or "FromFormAttribute" => "non-parameter",
                    _ => null
                };
                if (source != null)
                { return (prefix + (NamedString(attribute, "Name") is { Length: > 0 } name ? name : symbol.Name), source); }
            }
        }
        return (prefix + symbol.Name, inherited);
    }

    private static bool IsMvcQueryParameter(IParameterSymbol parameter)
    {
        return parameter.GetAttributes().Any(IsMvcQueryBinding);
    }

    private static bool IsMvcQueryBinding(AttributeData attribute)
    {
        return attribute.AttributeClass is { Name: "FromQueryAttribute" } binding &&
            NamespaceNames.Of(binding.ContainingNamespace) == "Microsoft.AspNetCore.Mvc";
    }

    // A minimal API body excludes route, query, header, form and service parameters.
    internal static bool IsBodyParameter(IParameterSymbol parameter)
    {
        return IsObjectParameter(RepositoryParameterGuard.NotNull(parameter, nameof(parameter)), null);
    }

    internal static bool IsObjectParameter(IParameterSymbol parameter, IMethodSymbol? handler)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        var element = BodyElementType(parameter.Type) ?? parameter.Type;
        if (parameter.RefKind != RefKind.None ||
            element is not INamedTypeSymbol { TypeKind: TypeKind.Class } type ||
            IsFrameworkNamespace(NamespaceNames.Of(type.ContainingNamespace)))
        {
            return false;
        }

        if (handler != null && IsMvcQueryParameter(parameter) && IsControllerAction(handler, coreOnly: true))
        { return true; }
        return !parameter.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.Name is "FromServicesAttribute" or "FromKeyedServicesAttribute" or "FromRouteAttribute" or
                "FromQueryAttribute" or "FromHeaderAttribute" or "FromFormAttribute" or "AsParametersAttribute");
    }

    // The element type of a collection a request body binds: a one-dimensional array, or a list,
    // enumerable, or read-only collection with one type argument. Null for any other type.
    internal static ITypeSymbol? BodyElementType(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return array.ElementType;
        }

        return type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } generic &&
            generic.Name is "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" or
                "ImmutableArray" or "IImmutableList" &&
            NamespaceNames.Of(generic.ContainingNamespace) is "System.Collections.Generic" or "System.Collections.Immutable"
                ? generic.TypeArguments[0]
                : null;
    }

    private static bool IsFrameworkNamespace(string name)
    {
        return name == "System" || name.StartsWith("System.", StringComparison.Ordinal) ||
            name == "Microsoft" || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    // A FastEndpoints endpoint derives from one of its endpoint base classes. Its HandleAsync
    // override is the handler its routes serve.
    internal static bool IsEndpointClass(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name is "Endpoint" or "EndpointWithoutRequest" &&
                NamespaceNames.Of(current.ContainingNamespace).StartsWith("FastEndpoints", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsEndpointHandler(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method.Name == "HandleAsync" &&
            !method.IsStatic &&
            method.ContainingType is { } type &&
            IsEndpointClass(type);
    }

    // The routes an endpoint's Configure method declares with the FastEndpoints helpers: a
    // verb helper with its patterns, or Verbs and Routes together, which serve every
    // combination. A route the configuration builds at run time is not read.
    private static ImmutableArray<HttpEntryRoute> FastEndpointRoutes(
        SemanticModel model,
        ClassDeclarationSyntax declaration,
        EndpointRoutePrefix globalPrefix,
        EndpointVersioning versioning,
        CancellationToken cancellationToken)
    {
        var configure = declaration.Members.OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(static method => method.Identifier.ValueText == "Configure" && method.ParameterList.Parameters.Count == 0);
        // Without a Configure method there is no route to read, which the default prefix records as unknown.
        var prefix = configure is null ? default : EndpointPrefix(model, configure, globalPrefix, cancellationToken);
        if (!prefix.Known)
        {
            // A prefix the configuration does not state as a constant cannot place these routes.
            return ImmutableArray<HttpEntryRoute>.Empty;
        }

        var version = versioning.Known ? EndpointVersion(model, configure!, versioning.DefaultVersion, cancellationToken) : null;
        if (version is not { } endpointVersion)
        {
            // A version the configuration does not state as a constant leaves these routes unread.
            return ImmutableArray<HttpEntryRoute>.Empty;
        }

        var routes = ImmutableArray.CreateBuilder<HttpEntryRoute>();
        var verbs = ImmutableArray.CreateBuilder<string>();
        var patterns = ImmutableArray.CreateBuilder<string>();
        foreach (var invocation in configure!.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method ||
                !IsFastEndpointsMethod(method))
            {
                continue;
            }

            var arguments = invocation.ArgumentList.Arguments;
            switch (method.Name)
            {
                case "Get" or "Post" or "Put" or "Delete" or "Patch" or "Options" or "Head":
                    foreach (var argument in arguments)
                    {
                        if (model.GetConstantValue(argument.Expression, cancellationToken).Value is string routePattern)
                        {
                            if (VersionedRoute(prefix.Value, routePattern, endpointVersion, versioning) is { } fullRoute)
                            {
                                routes.Add(new HttpEntryRoute(method.Name.ToUpperInvariant(), NormalizeRoute(fullRoute)));
                            }
                        }
                    }

                    break;

                case "Verbs":
                    foreach (var argument in arguments)
                    {
                        if (VerbName(model, argument.Expression, cancellationToken) is { } verb)
                        {
                            verbs.Add(verb);
                        }
                    }

                    break;

                case "Routes":
                    foreach (var argument in arguments)
                    {
                        if (model.GetConstantValue(argument.Expression, cancellationToken).Value is string pattern)
                        {
                            patterns.Add(pattern);
                        }
                    }

                    break;
            }
        }

        foreach (var verb in verbs)
        {
            foreach (var pattern in patterns)
            {
                if (VersionedRoute(prefix.Value, pattern, endpointVersion, versioning) is { } fullRoute)
                {
                    routes.Add(new HttpEntryRoute(verb, NormalizeRoute(fullRoute)));
                }
            }
        }

        return routes.ToImmutable();
    }

    // The versioning options that place a version segment on an endpoint's routes. Known is false
    // when an option is set to something other than a constant.
    private readonly record struct EndpointVersioning(bool Known, string? Prefix, string? RouteTemplate, bool? PrependToRoute, int DefaultVersion)
    {
        internal static EndpointVersioning Default => new(true, null, null, null, 0);

        internal static EndpointVersioning Unknown => new(false, null, null, null, 0);
    }

    // The version an endpoint serves: the number its Version call states, zero when it calls
    // DontVersion, and otherwise the global default. A version that is not a constant is unknown.
    private static int? EndpointVersion(
        SemanticModel model,
        MethodDeclarationSyntax configure,
        int defaultVersion,
        CancellationToken cancellationToken)
    {
        int? version = null;
        foreach (var invocation in configure.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method ||
                !IsFastEndpointsMethod(method))
            {
                continue;
            }

            if (method.Name == "DontVersion")
            {
                version = 0;
            }
            else if (method.Name == "Version" && invocation.ArgumentList.Arguments.Count > 0)
            {
                if (model.GetOperation(invocation, cancellationToken) is not IInvocationOperation call ||
                    AnalyzerSyntaxHelpers.FirstTwoArguments(call).First?.Value.ConstantValue is not { HasValue: true, Value: int number })
                {
                    return null;
                }

                version = number;
            }
        }

        return version ?? defaultVersion;
    }

    // The route an endpoint serves, built as FastEndpoints builds it: the global prefix, then the
    // version segment placed as the versioning options say, then the route. Null when a RouteTemplate
    // is set and the route does not contain it, which FastEndpoints rejects at startup.
    private static string? VersionedRoute(string? routePrefix, string pattern, int version, EndpointVersioning versioning)
    {
        var prefix = routePrefix ?? string.Empty;
        if (version == 0)
        {
            return JoinRoute(prefix, pattern);
        }

        var segment = (versioning.Prefix ?? "v") + version.ToString(CultureInfo.InvariantCulture);
        if (versioning.RouteTemplate is { } template)
        {
            var index = pattern.IndexOf(template, StringComparison.Ordinal);
            if (index < 0)
            {
                return null;
            }

            return JoinRoute(prefix, pattern.Substring(0, index) + segment + pattern.Substring(index + template.Length));
        }

        return versioning.PrependToRoute is true
            ? JoinRoute(JoinRoute(prefix, segment), pattern)
            : JoinRoute(JoinRoute(prefix, pattern), segment);
    }

    // A route prefix. Known is false when the configuration states it other than as a constant.
    // A known prefix with no value applies no prefix.
    private readonly record struct EndpointRoutePrefix(bool Known, string? Value)
    {
        internal static EndpointRoutePrefix None => new(true, null);

        internal static EndpointRoutePrefix Unknown => new(false, null);

        internal static EndpointRoutePrefix Of(string? value)
        {
            return new(true, value);
        }
    }

    // The prefix FastEndpoints applies to every endpoint, from the RoutePrefix that the
    // UseFastEndpoints configuration assigns. Without that configuration no prefix applies,
    // and a prefix assigned anything but a constant is unknown.
    // The UseFastEndpoints call that configures the application, with the model that binds it.
    private static (SemanticModel Model, InvocationExpressionSyntax Invocation)? UseFastEndpointsCall(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) || model is null)
            {
                continue;
            }

            foreach (var invocation in tree.GetRoot(cancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (InvokedName(invocation) == "UseFastEndpoints" &&
                    model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol { Name: "UseFastEndpoints" } method &&
                    IsFastEndpointsMethod(method))
                {
                    return (model, invocation);
                }
            }
        }

        return null;
    }

    private static EndpointRoutePrefix GlobalFastEndpointsPrefix(
        (SemanticModel Model, InvocationExpressionSyntax Invocation)? useFastEndpoints,
        CancellationToken cancellationToken)
    {
        if (useFastEndpoints is not { } call)
        {
            return EndpointRoutePrefix.None;
        }

        foreach (var assignment in call.Invocation.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RoutePrefix" })
            {
                return call.Model.GetConstantValue(assignment.Right, cancellationToken).Value is string prefix
                    ? EndpointRoutePrefix.Of(prefix)
                    : EndpointRoutePrefix.Unknown;
            }
        }

        return EndpointRoutePrefix.None;
    }

    // The versioning FastEndpoints applies, from the Versioning assignments in the UseFastEndpoints
    // configuration. Without that configuration the defaults apply. An option assigned anything
    // but a constant makes the whole versioning unknown.
    private static EndpointVersioning GlobalFastEndpointsVersioning(
        (SemanticModel Model, InvocationExpressionSyntax Invocation)? useFastEndpoints,
        CancellationToken cancellationToken)
    {
        if (useFastEndpoints is not { } call)
        {
            return EndpointVersioning.Default;
        }

        string? prefix = null;
        string? routeTemplate = null;
        bool? prependToRoute = null;
        var defaultVersion = 0;
        foreach (var assignment in call.Invocation.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Left is not MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: var option,
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Versioning" }
                })
            {
                continue;
            }

            var value = call.Model.GetConstantValue(assignment.Right, cancellationToken).Value;
            switch (option)
            {
                case "Prefix" when value is string text:
                    prefix = text;
                    break;

                case "RouteTemplate" when value is string template:
                    routeTemplate = template;
                    break;

                case "PrependToRoute" when value is bool flag:
                    prependToRoute = flag;
                    break;

                case "DefaultVersion" when value is int number:
                    defaultVersion = number;
                    break;

                case "Prefix" or "RouteTemplate" or "PrependToRoute" or "DefaultVersion":
                    return EndpointVersioning.Unknown;
            }
        }

        return new EndpointVersioning(true, prefix, routeTemplate, prependToRoute, defaultVersion);
    }

    // The prefix an endpoint's routes carry: its RoutePrefixOverride when it declares one,
    // otherwise the global prefix, resolved as FastEndpoints does. A global prefix that is
    // absent or empty applies to no endpoint, even one that overrides it, and an override of
    // exactly the empty string removes the prefix.
    private static EndpointRoutePrefix EndpointPrefix(
        SemanticModel model,
        MethodDeclarationSyntax configure,
        EndpointRoutePrefix globalPrefix,
        CancellationToken cancellationToken)
    {
        if (!globalPrefix.Known)
        {
            return EndpointRoutePrefix.Unknown;
        }

        var globalValue = NormalizePrefix(globalPrefix.Value);
        if (globalValue is null)
        {
            return EndpointRoutePrefix.None;
        }

        EndpointRoutePrefix? overridden = null;
        foreach (var invocation in configure.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol { Name: "RoutePrefixOverride" } method &&
                IsFastEndpointsMethod(method) &&
                invocation.ArgumentList.Arguments.Count == 1)
            {
                overridden = model.GetConstantValue(invocation.ArgumentList.Arguments[0].Expression, cancellationToken).Value is string text
                    ? EndpointRoutePrefix.Of(text)
                    : EndpointRoutePrefix.Unknown;
            }
        }

        if (overridden is not { } chosen)
        {
            return EndpointRoutePrefix.Of(globalValue);
        }

        if (!chosen.Known)
        {
            return EndpointRoutePrefix.Unknown;
        }

        if (chosen.Value is { Length: 0 })
        {
            return EndpointRoutePrefix.None;
        }

        return EndpointRoutePrefix.Of(NormalizePrefix(chosen.Value) ?? globalValue);
    }

    // FastEndpoints trims the slashes from a prefix, and a prefix left with nothing applies none.
    private static string? NormalizePrefix(string? prefix)
    {
        var trimmed = prefix?.Trim('/');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    // A verb given as a string, or as a member of the Http enum.
    private static string? VerbName(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellationToken)
    {
        if (model.GetConstantValue(expression, cancellationToken).Value is string text)
        {
            return text.ToUpperInvariant();
        }

        return model.GetSymbolInfo(expression, cancellationToken).Symbol is IFieldSymbol field
            ? field.Name.ToUpperInvariant()
            : null;
    }

    private static bool IsFastEndpointsMethod(IMethodSymbol method)
    {
        return method.ContainingType is { } type &&
            NamespaceNames.Of(type.ContainingNamespace).StartsWith("FastEndpoints", StringComparison.Ordinal);
    }

    private static string? ControllerVerb(INamedTypeSymbol? attributeClass)
    {
        var verb = attributeClass?.Name switch
        {
            "HttpGetAttribute" => "GET",
            "HttpPostAttribute" => "POST",
            "HttpPutAttribute" => "PUT",
            "HttpDeleteAttribute" => "DELETE",
            "HttpPatchAttribute" => "PATCH",
            _ => null
        };
        return verb is not null && IsControllerNamespace(NamespaceNames.Of(attributeClass!.ContainingNamespace))
            ? verb
            : null;
    }
}
