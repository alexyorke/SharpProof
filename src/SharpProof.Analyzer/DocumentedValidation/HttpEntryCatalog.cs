using System.Text.RegularExpressions;

namespace SharpProof.Analyzer;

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

internal static class HttpEntryCatalog
{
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
        var configuration = new Lazy<(EndpointRoutePrefix Prefix, EndpointVersioning Versioning)>(() =>
            GlobalFastEndpointsConfiguration(UseFastEndpointsCall(compilation, cancellationToken), cancellationToken));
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
                    case InvocationExpressionSyntax invocation when InvokedName(invocation) is { } name &&
                        name.StartsWith("Map", StringComparison.Ordinal):
                        if (OpenApiDocumentReader.HttpVerb(name.Substring(3)) is { } verb)
                        {
                            if (MinimalApiRegistration(model, invocation, verb, cancellationToken) is { } registration)
                            {
                                Add(routes, registration.Handler, registration.Route);
                            }
                        }
                        else if (name == "MapMethods")
                        {
                            foreach (var registration in MinimalApiMethodsRegistration(model, invocation, cancellationToken))
                            {
                                Add(routes, registration.Handler, registration.Route);
                            }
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
        return declaration.AttributeLists.Count > 0 ||
            declaration.ParameterList.Parameters.Any(static parameter => parameter.AttributeLists.Count > 0);
    }

    internal static string NormalizeRoute(string route)
    {
        route = RepositoryParameterGuard.NotNull(route, nameof(route));
        var trimmed = route.Trim('/');
        var normalized = RouteParameter.Replace(trimmed, "{$1}");
        return normalized.Length == 0 ? "/" : "/" + normalized;
    }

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

    internal static bool DataAnnotationsEnforcedByFastEndpoints(Compilation compilation, FluentRules rules)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        rules = RepositoryParameterGuard.NotNull(rules, nameof(rules));
        return !rules.Present && DataAnnotationsSupportEnabled(compilation);
    }

    private static bool AnyInTypeChain(INamedTypeSymbol? type, Func<INamedTypeSymbol, bool> predicate)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (predicate(current)) { return true; }
        }
        return false;
    }

    private static bool IsControllerAction(IMethodSymbol handler, bool coreOnly = false)
    {
        var inNamespace = AnyInTypeChain(handler.ContainingType, current =>
        {
            var name = NamespaceNames.Of(current.ContainingNamespace);
            return coreOnly ? name.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal) : IsControllerNamespace(name);
        });

        return inNamespace || handler.GetAttributes().Any(static attribute => attribute.AttributeClass is { } type &&
            ControllerVerb(type) != null && NamespaceNames.Of(type.ContainingNamespace) == "Microsoft.AspNetCore.Mvc");
    }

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
        return AnyInTypeChain(type, static current => current.GetAttributes().Any(IsApiController)) ||
            type.ContainingAssembly.GetAttributes().Any(IsApiController);
    }

    private static readonly ConditionalWeakTable<Compilation, StrongBox<(bool Validation, bool Annotations)>> FrameworkSwitches = new();

    private static bool ValidationRegistered(Compilation compilation)
    { return FrameworkSwitches.GetValue(compilation, static c => new StrongBox<(bool, bool)>(FrameworkSwitchesOf(c))).Value.Validation; }

    private static bool DataAnnotationsSupportEnabled(Compilation compilation)
    { return FrameworkSwitches.GetValue(compilation, static c => new StrongBox<(bool, bool)>(FrameworkSwitchesOf(c))).Value.Annotations; }

    private static (bool Validation, bool Annotations) FrameworkSwitchesOf(Compilation compilation)
    {
        var validation = false;
        var annotations = false;
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot();
            if (!validation)
            {
                var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(static call => InvokedName(call) == "AddValidation")
                    .ToImmutableArray();
                if (!calls.IsEmpty && AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) && model is not null)
                {
                    foreach (var call in calls)
                    {
                        if (model.GetOperation(call) is IInvocationOperation { TargetMethod: { IsExtensionMethod: true } method } &&
                            NamespaceNames.Of(method.ContainingNamespace) == "Microsoft.Extensions.DependencyInjection")
                        {
                            validation = true;
                            break;
                        }
                    }
                }
            }
            if (!annotations)
            {
                foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    var name = assignment.Left switch
                    {
                        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                        _ => null,
                    };
                    if (name == "EnableDataAnnotationsSupport" && assignment.Right.IsKind(SyntaxKind.TrueLiteralExpression))
                    {
                        annotations = true;
                        break;
                    }
                }
            }
            if (validation && annotations)
            { break; }
        }

        return (validation, annotations);
    }

    internal static DeclaredValidation DeclaredFrameworkValidation(IParameterSymbol parameter)
    { return DataAnnotationValidation(RepositoryParameterGuard.NotNull(parameter, nameof(parameter)).GetAttributes(), includeRequired: true); }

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
        return MinimalApiTarget(model, invocation, handlerOrdinal: 1, cancellationToken) is { } target
            ? (target.Handler, new HttpEntryRoute(verb, NormalizeRoute(target.Route)))
            : null;
    }

    private static ImmutableArray<(IMethodSymbol Handler, HttpEntryRoute Route)> MinimalApiMethodsRegistration(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        if (MinimalApiTarget(model, invocation, handlerOrdinal: 2, cancellationToken) is not { } target)
        {
            return [];
        }

        var methodsOrdinal = (target.Operation.TargetMethod.IsExtensionMethod ? 1 : 0) + 1;
        if (target.Operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == methodsOrdinal)?.Value
                is not IArrayCreationOperation methods)
        {
            return [];
        }

        var routes = ImmutableArray.CreateBuilder<(IMethodSymbol Handler, HttpEntryRoute Route)>();
        foreach (var element in methods.Initializer.ElementValues)
        {
            if (OpenApiDocumentReader.HttpVerb(model.GetConstantValue(element.Syntax, cancellationToken).Value as string) is { } verb)
            {
                routes.Add((target.Handler, new HttpEntryRoute(verb, NormalizeRoute(target.Route))));
            }
        }

        return routes.ToImmutable();
    }

    private static (IMethodSymbol Handler, string Route, IInvocationOperation Operation)? MinimalApiTarget(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        int handlerOrdinal,
        CancellationToken cancellationToken)
    {
        if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol map ||
            !NamespaceNames.Of(map.ContainingNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
        {
            return null;
        }

        if (model.GetOperation(invocation, cancellationToken) is not IInvocationOperation operation ||
            AnalyzerSyntaxHelpers.FirstTwoArguments(operation).First is not { Syntax: ArgumentSyntax route } ||
            model.GetConstantValue(route.Expression, cancellationToken).Value is not string pattern ||
            operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal ==
                (operation.TargetMethod.IsExtensionMethod ? 1 : 0) + handlerOrdinal) is not { } target ||
            HandlerSymbol(target.Value) is not { } handler)
        {
            return null;
        }

        var receiver = RouteReceiver(invocation, operation);
        if (RoutePrefix(model, receiver, depth: 0, cancellationToken) is not { } prefix)
        {
            return null;
        }

        return (handler, JoinRoute(prefix, pattern), operation);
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

    private static IMethodSymbol? HandlerSymbol(IOperation value)
    {
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        { value = conversion.Operand; }
        if (value is IDelegateCreationOperation creation)
        { value = creation.Target; }
        return value switch
        {
            IMethodReferenceOperation { Method.MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction } reference => reference.Method,
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            _ => null
        };
    }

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

                return parent;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                var declaration = DeclaringInitializer(model, receiver, cancellationToken, out var uncertain);
                if (uncertain)
                { return null; }
                if (declaration is null)
                {
                    return string.Empty;
                }

                if (declaration.SyntaxTree != model.SyntaxTree)
                {
                    if (!AnalyzedTrees.TryGetSemanticModel(model.Compilation, declaration.SyntaxTree, out var owner) || owner is null)
                    {
                        return null;
                    }

                    model = owner;
                }

                return RoutePrefix(model, declaration, depth + 1, cancellationToken);
            case ObjectCreationExpressionSyntax:
                return string.Empty;
            default:
                return null;
        }
    }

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
                uncertain = true;
                return null;
            }
            if (syntax is VariableDeclaratorSyntax variable)
            {
                var value = variable.Initializer?.Value;
                if (symbol is ILocalSymbol && variable.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>() is { } local)
                {
                    var scope = local.Parent is GlobalStatementSyntax top ? top.Parent! : local.Parent!;
                    foreach (var statement in scope.DescendantNodes(node => node.Span.Contains(name.Span) ||
                        node is GlobalStatementSyntax).OfType<StatementSyntax>())
                    {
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

    private static ImmutableArray<HttpEntryRoute> ControllerRoutes(IMethodSymbol method)
    {
        var attributes = method.GetAttributes();
        if (!attributes.Any(static attribute => ControllerVerb(attribute.AttributeClass) is not null))
        {
            return [];
        }

        var type = method.ContainingType!;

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
            if (verb is null) { continue; }

            var template = attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: string text }
                ? text
                : string.Empty;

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

    private static bool IsControllerNamespace(string name)
    {
        return name.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal) ||
            name.StartsWith("System.Web.Http", StringComparison.Ordinal);
    }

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

    private static ImmutableArray<string> TriggerMethods(AttributeData attribute)
    {
        var verbs = ImmutableArray.CreateBuilder<string>();
        foreach (var argument in attribute.ConstructorArguments.SelectMany(static argument =>
            argument.Kind == TypedConstantKind.Array ? (argument.IsNull ? [] : argument.Values) : [argument]))
        {
            if (argument.Value is string verb) { verbs.Add(verb.ToUpperInvariant()); }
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

    internal static bool IsBodyParameter(IParameterSymbol parameter)
    { return IsObjectParameter(RepositoryParameterGuard.NotNull(parameter, nameof(parameter)), null); }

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

    internal static bool IsEndpointClass(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return AnyInTypeChain(type.BaseType, static current => current.Name is "Endpoint" or "EndpointWithoutRequest" &&
            NamespaceNames.Of(current.ContainingNamespace).StartsWith("FastEndpoints", StringComparison.Ordinal));
    }

    internal static bool IsEndpointHandler(IMethodSymbol method)
    {
        var checkedMethod = RepositoryParameterGuard.NotNull(method, nameof(method));
        return checkedMethod.Name == "HandleAsync" && !checkedMethod.IsStatic &&
            checkedMethod.ContainingType is { } type && IsEndpointClass(type);
    }

    private static ImmutableArray<HttpEntryRoute> FastEndpointRoutes(
        SemanticModel model,
        ClassDeclarationSyntax declaration,
        EndpointRoutePrefix globalPrefix,
        EndpointVersioning versioning,
        CancellationToken cancellationToken)
    {
        var configure = declaration.Members.OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(static method => method.Identifier.ValueText == "Configure" && method.ParameterList.Parameters.Count == 0);
        var prefix = configure is null ? default : EndpointPrefix(model, configure, globalPrefix, cancellationToken);
        if (!prefix.Known)
        {
            return ImmutableArray<HttpEntryRoute>.Empty;
        }

        var version = versioning.Known ? EndpointVersion(model, configure!, versioning.DefaultVersion, cancellationToken) : null;
        if (version is not { } endpointVersion)
        {
            return ImmutableArray<HttpEntryRoute>.Empty;
        }

        var routes = ImmutableArray.CreateBuilder<HttpEntryRoute>();
        var verbs = ImmutableArray.CreateBuilder<string>();
        var patterns = ImmutableArray.CreateBuilder<string>();

        void AddRoute(string verb, string pattern)
        {
            if (VersionedRoute(prefix.Value, pattern, endpointVersion, versioning) is { } fullRoute)
            { routes.Add(new HttpEntryRoute(verb, NormalizeRoute(fullRoute))); }
        }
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
                case var name when OpenApiDocumentReader.HttpVerb(name) is { } verb:
                    foreach (var argument in arguments)
                    {
                        if (model.GetConstantValue(argument.Expression, cancellationToken).Value is string routePattern)
                        { AddRoute(verb, routePattern); }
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
            { AddRoute(verb, pattern); }
        }

        return routes.ToImmutable();
    }

    private readonly record struct EndpointVersioning(bool Known, string? Prefix, string? RouteTemplate, bool? PrependToRoute, int DefaultVersion)
    {
        internal static EndpointVersioning Default => new(true, null, null, null, 0);

        internal static EndpointVersioning Unknown => new(false, null, null, null, 0);
    }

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

    private readonly record struct EndpointRoutePrefix(bool Known, string? Value)
    {
        internal static EndpointRoutePrefix None => new(true, null);

        internal static EndpointRoutePrefix Unknown => new(false, null);

        internal static EndpointRoutePrefix Of(string? value) => new(true, value);
    }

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

    private static (EndpointRoutePrefix Prefix, EndpointVersioning Versioning) GlobalFastEndpointsConfiguration(
        (SemanticModel Model, InvocationExpressionSyntax Invocation)? useFastEndpoints,
        CancellationToken cancellationToken)
    {
        if (useFastEndpoints is not { } call)
        {
            return (EndpointRoutePrefix.None, EndpointVersioning.Default);
        }

        EndpointRoutePrefix? prefix = null;
        string? versionPrefix = null;
        string? routeTemplate = null;
        bool? prependToRoute = null;
        var defaultVersion = 0;
        var versioningUnknown = false;
        foreach (var assignment in call.Invocation.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var option, Expression: var target })
            {
                continue;
            }

            var value = call.Model.GetConstantValue(assignment.Right, cancellationToken).Value;
            if (prefix is null && option == "RoutePrefix")
            {
                prefix = value is string text ? EndpointRoutePrefix.Of(text) : EndpointRoutePrefix.Unknown;
                continue;
            }
            if (target is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Versioning" })
            {
                continue;
            }

            switch (option)
            {
                case "Prefix" when value is string text:
                    versionPrefix = text;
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
                    versioningUnknown = true;
                    break;
            }
        }

        return (prefix ?? EndpointRoutePrefix.None,
            versioningUnknown ? EndpointVersioning.Unknown : new EndpointVersioning(true, versionPrefix, routeTemplate, prependToRoute, defaultVersion));
    }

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

    private static string? NormalizePrefix(string? prefix)
    {
        var trimmed = prefix?.Trim('/');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? VerbName(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellationToken)
    {
        return model.GetConstantValue(expression, cancellationToken).Value is string text
            ? text.ToUpperInvariant()
            : model.GetSymbolInfo(expression, cancellationToken).Symbol is IFieldSymbol field ? field.Name.ToUpperInvariant() : null;
    }

    private static bool IsFastEndpointsMethod(IMethodSymbol method)
    {
        return method.ContainingType is { } type &&
            NamespaceNames.Of(type.ContainingNamespace).StartsWith("FastEndpoints", StringComparison.Ordinal);
    }

    private static string? ControllerVerb(INamedTypeSymbol? attributeClass) =>
        attributeClass is { Name: { Length: >= 16 } name } &&
        name.StartsWith("Http", StringComparison.Ordinal) &&
        name.EndsWith("Attribute", StringComparison.Ordinal) &&
        IsControllerNamespace(NamespaceNames.Of(attributeClass.ContainingNamespace))
            ? OpenApiDocumentReader.HttpVerb(name.Substring(4, name.Length - 13))
            : null;
}
