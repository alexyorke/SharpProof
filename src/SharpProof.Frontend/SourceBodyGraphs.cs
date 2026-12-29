using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static class SourceBodyGraphs
{
    // Roslyn's graph for the explicit static constructor omits the initializers
    // that run immediately before its body. Keep declaration order across parts
    // and variables in a declaration, matching Roslyn's emitted .cctor order.
    internal static ImmutableArray<(IPropertySymbol? Property, EqualsValueClauseSyntax Clause)> StaticInitializerClauses(
        INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        var parts = new Dictionary<SyntaxNode, int>(type.DeclaringSyntaxReferences.Length);
        for (var index = 0; index < type.DeclaringSyntaxReferences.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parts[type.DeclaringSyntaxReferences[index].GetSyntax(cancellationToken)] = index;
        }
        var members = type.GetMembers();
        var clauses = ImmutableArray.CreateBuilder<(int Part, IPropertySymbol? Property, EqualsValueClauseSyntax Clause)>();
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!member.IsStatic || member.IsImplicitlyDeclared ||
                member is not (IFieldSymbol { IsConst: false } or IPropertySymbol or IEventSymbol))
            { continue; }
            if (member is IPropertySymbol { PartialDefinitionPart: not null } or
                IEventSymbol { PartialDefinitionPart: not null })
            { continue; }
            ISymbol? partialImplementation = member switch
            {
                IPropertySymbol { PartialImplementationPart: { } propertyImplementation } => propertyImplementation,
                IEventSymbol { PartialImplementationPart: { } eventImplementation } => eventImplementation,
                _ => null
            };
            var foundForMember = false;
            if (!Collect(member, ref foundForMember) ||
                partialImplementation != null && !Collect(partialImplementation, ref foundForMember))
            { return default; }

            bool Collect(ISymbol source, ref bool found)
            {
                foreach (var reference in source.DeclaringSyntaxReferences)
                {
                    var clause = MemberInitializer(reference.GetSyntax(cancellationToken));
                    if (clause == null)
                    { continue; }
                    if (partialImplementation != null && found)
                    { return false; }
                    var container = clause.FirstAncestorOrSelf<TypeDeclarationSyntax>();
                    if (container == null || !parts.TryGetValue(container, out var part))
                    { return false; }
                    clauses.Add((part, member as IPropertySymbol, clause));
                    found = true;
                }
                return true;
            }
        }
        return [.. clauses.OrderBy(static item => item.Part).ThenBy(static item => item.Clause.SpanStart)
            .Select(static item => (item.Property, item.Clause))];

        static EqualsValueClauseSyntax? MemberInitializer(SyntaxNode node) => node switch
        {
            VariableDeclaratorSyntax variable => variable.Initializer,
            PropertyDeclarationSyntax property => property.Initializer,
            _ => null
        };
    }

    internal static bool IsBodyDeclaration(SyntaxNode? declaration)
    {
        return declaration is MethodDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or
            AccessorDeclarationSyntax or ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } or
            ConstructorDeclarationSyntax or LocalFunctionStatementSyntax;
    }

    internal static bool HasEventAccessorBody(SyntaxNode? declaration)
    {
        return declaration is AccessorDeclarationSyntax { Parent.Parent: EventDeclarationSyntax } accessor &&
            (accessor.Body != null || accessor.ExpressionBody != null);
    }

    internal static bool IsReadOnlyFieldAddress(IMethodSymbol method, SyntaxNode declaration, SemanticModel model,
        CancellationToken cancellationToken)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        if (method is not
            {
                ReturnsByRefReadonly: true, MethodKind: MethodKind.Ordinary or MethodKind.PropertyGet,
                Parameters.IsEmpty: true, Arity: 0, IsAbstract: false, IsExtern: false
            } ||
            method.ContainingType.TypeKind != TypeKind.Class &&
                !(method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct) ||
            method.ReturnType.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            CSharpOperationSemantics.HasSynchronizedEntry(method))
        { return false; }
        var expression = declaration switch
        {
            MethodDeclarationSyntax member => member.ExpressionBody?.Expression ?? SingleReturn(member.Body),
            AccessorDeclarationSyntax accessor => accessor.ExpressionBody?.Expression ?? SingleReturn(accessor.Body),
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        return expression is RefExpressionSyntax reference &&
            model.GetOperation(reference.Expression, cancellationToken) is IFieldReferenceOperation
            {
                Field: { IsVolatile: false, IsConst: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } field,
                Instance: null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
            } && field.IsStatic == method.IsStatic &&
            SymbolEqualityComparer.Default.Equals(field.ContainingType, method.ContainingType) &&
            SymbolEqualityComparer.Default.Equals(field.Type, method.ReturnType);

        static ExpressionSyntax? SingleReturn(BlockSyntax? body)
        {
            return body is { Statements.Count: 1 } && body.Statements[0] is ReturnStatementSyntax statement
                ? statement.Expression : null;
        }
    }

    internal static bool IsAdmittedReferenceReturn(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            !method.IsAbstract && !method.IsExtern && !method.IsAsync &&
            CSharpOperationSemantics.IsValueDomain(method.ReturnType) &&
            !CSharpOperationSemantics.HasSynchronizedEntry(method);
    }

    internal static IMethodSymbol? BodySymbol(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        return declaration switch
        {
            ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax property } =>
                (model.GetDeclaredSymbol(property, cancellationToken) as IPropertySymbol)?.GetMethod,
            AnonymousFunctionExpressionSyntax => model.GetSymbolInfo(declaration, cancellationToken).Symbol as IMethodSymbol,
            _ => model.GetDeclaredSymbol(declaration, cancellationToken) as IMethodSymbol
        };
    }

    internal static ControlFlowGraph? CreateGraph(SyntaxNode declaration, IMethodSymbol method, SemanticModel model,
        CancellationToken cancellationToken, bool shareOwnerStorage = false, bool checkExpressionTree = true,
        TotalLoweringContext? standaloneContext = null)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        var (support, graphModel) = CompilationModelProvider.GetGraphModel(model, declaration, cancellationToken);
        if (support == CompilerSupport.Unsupported || graphModel == null)
        { return null; }
        model = graphModel;
        try
        {
            switch (declaration)
            {
                case ConstructorDeclarationSyntax constructor:
                    if (method.MethodKind == MethodKind.StaticConstructor)
                    {
                        return constructor.Initializer == null && !method.IsExtern && !method.IsImplicitlyDeclared &&
                            !StaticInitializerClauses(method.ContainingType, cancellationToken).IsDefault
                            ? ControlFlowGraph.Create(constructor, model, cancellationToken) : null;
                    }
                    return CSharpOperationSemantics.IsDirectObjectConstructor(method, true, cancellationToken, allowMetadataBase: true) ||
                        constructor.Initializer == null && CSharpOperationSemantics.CanLowerOpenStructConstructor(method) ||
                        CSharpOperationSemantics.IsDelegatingOpaqueStructConstructor(method, cancellationToken)
                        ? ControlFlowGraph.Create(constructor, model, cancellationToken) : null;
                case LocalFunctionStatementSyntax local:
                    if (model.GetOperation(local, cancellationToken) is not { } operation ||
                        !shareOwnerStorage && Captures(operation, method, cancellationToken) &&
                            (standaloneContext == null || method.RefKind != RefKind.None ||
                                method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
                                local.DescendantNodes().Any(static node => node is YieldStatementSyntax) ||
                                !BindStableInputs(operation, method, model, standaloneContext, cancellationToken)))
                    { return null; }
                    var owner = local.Ancestors().FirstOrDefault(node => node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax ||
                        IsBodyDeclaration(node));
                    var ownerSymbol = owner == null ? null : model.GetDeclaredSymbol(owner, cancellationToken) as IMethodSymbol ??
                        (owner.Parent?.Parent is BasePropertyDeclarationSyntax property
                            ? (model.GetDeclaredSymbol(property, cancellationToken) as IPropertySymbol)?.GetMethod : null);
                    return owner is null or AnonymousFunctionExpressionSyntax || ownerSymbol == null ? null
                        : CreateGraph(owner, ownerSymbol, model, cancellationToken)?.GetLocalFunctionControlFlowGraph(method, cancellationToken);
                case AnonymousFunctionExpressionSyntax anonymous:
                    return CreateAnonymousFunctionGraph(anonymous, model, checkExpressionTree, standaloneContext, cancellationToken);
                default:
                    return ControlFlowGraph.Create(declaration, model, cancellationToken);
            }
        }
        catch (ArgumentException)
        { return null; }
    }

    private static ControlFlowGraph? CreateAnonymousFunctionGraph(AnonymousFunctionExpressionSyntax anonymous,
        SemanticModel model, bool checkExpressionTree, TotalLoweringContext? context, CancellationToken cancellationToken)
    {
        if (IsInExpressionTree(anonymous, model, cancellationToken) &&
                (checkExpressionTree || QuotedLambdaBody.Conversion(model, anonymous, cancellationToken) == null) ||
            model.GetOperation(anonymous, cancellationToken) is not IAnonymousFunctionOperation operation)
        { return null; }
        if (Captures(operation, operation.Symbol, cancellationToken) &&
            (context is not { AdmitsAnonymousFunction: true } ||
                !BindStableInputs(operation, operation.Symbol, model, context, cancellationToken)))
        { return null; }
        IOperation root = operation;
        while (root.Parent is { } parent)
        { root = parent; }
        return FindAnonymousFunctionGraph(ControlFlowGraph.Create(root.Syntax, model, cancellationToken), anonymous, cancellationToken);
    }

    // This is a standalone analysis. Inlined calls use the caller's actual frame
    // via shareOwnerStorage and must never manufacture independent inputs.
    private static bool BindStableInputs(IOperation operation, IMethodSymbol method, SemanticModel model,
        TotalLoweringContext context, CancellationToken cancellationToken)
    {
        var captures = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (method.IsStatic || !SymbolEqualityComparer.Default.Equals(context.Target, method) ||
            Captures(operation, method, cancellationToken, inputs: captures))
        { return false; }
        var owner = method.ContainingSymbol as IMethodSymbol;
        if (captures.Count != 0 && (owner == null || !captures.All(variable => StableCapture(variable, owner, model, cancellationToken))))
        { return false; }
        if (operation.Descendants().Any(static use => use is IInstanceReferenceOperation
            { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
        {
            if (method.ContainingType.TypeKind != TypeKind.Class)
            { return false; }
            context.ModelReceiver();
            if (context.Receiver == null)
            { return false; }
        }
        if (captures.Count != 0)
        {
            context.ModelCaptureInputs(owner!, [.. captures.OrderBy(static symbol => symbol.Locations.FirstOrDefault()?.SourceSpan.Start)]);
        }
        return true;
    }

    // Bind an enclosing cell once at function entry only if it cannot change.
    // A write in a sibling closure can run between reads, even across an await.
    internal static bool StableCapture(ISymbol variable, IMethodSymbol owner, SemanticModel model, CancellationToken cancellationToken)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        if (!SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, owner))
        { return false; }
        if (variable is IParameterSymbol { RefKind: RefKind.None, IsThis: false } parameter &&
            IsInputType(parameter.Type) && owner.DeclaringSyntaxReferences.Length == 1)
        {
            var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
            SyntaxNode? body = declaration switch
            {
                ConstructorDeclarationSyntax { Initializer: not null } => null,
                BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
                LocalFunctionStatementSyntax local => (SyntaxNode?)local.Body ?? local.ExpressionBody?.Expression,
                AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
                AnonymousFunctionExpressionSyntax lambda => lambda.Body,
                _ => null
            };
            return body != null && Unwritten(body);
        }

        // Starting in C# 5, each iteration owns its own read-only variable.
        if (variable is ILocalSymbol { RefKind: RefKind.None, IsForEach: true } item &&
            model.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp5 })
        { return IsInputType(item.Type); }

        // A local initializer is itself a write. Exclude that one assignment
        // while checking both its expression and the rest of the enclosing body.
        return variable is ILocalSymbol { RefKind: RefKind.None, DeclaringSyntaxReferences.Length: 1 } localVariable &&
            IsInputType(localVariable.Type) &&
            localVariable.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax
            {
                Initializer.Value: { } expression,
                Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax statement }
            } &&
            RegionDataFlow.Analyze(model, statement) is { Succeeded: true } flow &&
            !flow.WrittenOutside.Contains(variable, SymbolEqualityComparer.Default) && Unwritten(expression);

        bool Unwritten(SyntaxNode region)
        {
            return RegionDataFlow.Analyze(model, region) is { Succeeded: true } analysis &&
                !analysis.WrittenInside.Contains(variable, SymbolEqualityComparer.Default) &&
                !analysis.UnsafeAddressTaken.Contains(variable, SymbolEqualityComparer.Default);
        }

        static bool IsInputType(ITypeSymbol type)
        {
            return CSharpOperationSemantics.IsScalar(type) || CSharpOperationSemantics.IsReferenceDomain(type) ||
                CSharpOperationSemantics.IsFloatingPoint(type) ||
                type is INamedTypeSymbol
                    { IsUnmanagedType: true, IsRefLikeType: false, IsReadOnly: true, DeclaringSyntaxReferences.IsEmpty: true };
        }
    }

    internal static bool IsInExpressionTree(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        node = RepositoryParameterGuard.NotNull(node, nameof(node));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        for (SyntaxNode? current = node; current != null; current = current.Parent)
        {
            if (current is AnonymousFunctionExpressionSyntax function &&
                IsExpressionType(model.GetTypeInfo(function, cancellationToken).ConvertedType))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsExpressionType(ITypeSymbol? type)
    {
        for (; type != null; type = type.BaseType)
        {
            if (type is
                {
                    Name: "Expression",
                    ContainingType: null,
                    ContainingNamespace:
                    {
                        Name: "Expressions",
                        ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                    }
                })
            { return true; }
        }
        return false;
    }

    private static ControlFlowGraph? FindAnonymousFunctionGraph(ControlFlowGraph? graph, SyntaxNode anonymous,
        CancellationToken cancellationToken)
    {
        foreach (var block in graph?.Blocks ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<IOperation> operations = block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;
            foreach (var flow in operations.SelectMany(static operation => operation.DescendantsAndSelf()).OfType<IFlowAnonymousFunctionOperation>())
            {
                if (!flow.Syntax.Span.Contains(anonymous.Span))
                { continue; }
                var nested = graph!.GetAnonymousFunctionControlFlowGraph(flow, cancellationToken);
                return flow.Syntax == anonymous ? nested : FindAnonymousFunctionGraph(nested, anonymous, cancellationToken);
            }
        }
        var owner = graph?.LocalFunctions.FirstOrDefault(local => local.DeclaringSyntaxReferences.Any(reference =>
            reference.SyntaxTree == anonymous.SyntaxTree && reference.Span.Contains(anonymous.Span)));
        return owner == null ? null
            : FindAnonymousFunctionGraph(graph!.GetLocalFunctionControlFlowGraph(owner, cancellationToken), anonymous, cancellationToken);
    }

    private static bool Captures(IOperation body, IMethodSymbol method, CancellationToken cancellationToken,
        ImmutableHashSet<IMethodSymbol>.Builder? visited = null, HashSet<ISymbol>? inputs = null)
    {
        if (visited is null)
        {
            visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
            visited.Add(method);
        }
        return body.Descendants().Any(operation => operation switch
        {
            ILocalReferenceOperation local => NeedsFrame(local, local.Local),
            IParameterReferenceOperation parameter => NeedsFrame(parameter, parameter.Parameter),
            IInstanceReferenceOperation instance => inputs == null && (method.MethodKind != MethodKind.AnonymousFunction ||
                instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance),
            ILocalFunctionOperation => true,
            IAnonymousFunctionOperation nested => inputs != null ||
                method is not { MethodKind: MethodKind.AnonymousFunction, ContainingSymbol: IMethodSymbol } ||
                nested.Syntax is not AnonymousFunctionExpressionSyntax,
            IInvocationOperation invocation => LocalFunctionCaptures(body, invocation.TargetMethod, visited, cancellationToken),
            IMethodReferenceOperation reference => LocalFunctionCaptures(body, reference.Method, visited, cancellationToken),
            _ => false
        });

        bool NeedsFrame(IOperation reference, ISymbol variable)
        {
            if (OwnedByFunction(reference, variable, method))
            { return false; }
            if (inputs == null)
            { return true; }
            inputs.Add(variable);
            return false;
        }
    }

    private static bool OwnedByFunction(IOperation reference, ISymbol variable, IMethodSymbol method)
    {
        if (method.MethodKind == MethodKind.AnonymousFunction)
        {
            for (var parent = reference.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation function)
                { return SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, function.Symbol); }
            }
        }
        return SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, method);
    }

    internal static ImmutableArray<ISymbol> SharedOwnerStorage(LocalFunctionStatementSyntax local, IMethodSymbol method, IMethodSymbol owner,
        SemanticModel model, CancellationToken cancellationToken, bool allowReceiver = false)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        if (method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            model.GetOperation(local, cancellationToken) is not { } body)
        { return default; }
        var visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        visited.Add(method);
        var captured = EmptySymbolSet.Default.ToBuilder();
        var receiver = false;
        var owned = true;
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (operation)
            {
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when allowReceiver:
                    receiver = true;
                    break;
                case IInstanceReferenceOperation or ILocalFunctionOperation or IAnonymousFunctionOperation or IMethodReferenceOperation:
                    return default;
                case IInvocationOperation invocation when LocalFunctionCaptures(body, invocation.TargetMethod, visited, cancellationToken):
                    return default;
                case ILocalReferenceOperation reference when !SymbolEqualityComparer.Default.Equals(reference.Local.ContainingSymbol, method):
                    owned &= SymbolEqualityComparer.Default.Equals(reference.Local.ContainingSymbol, owner) && reference.Local.RefKind == RefKind.None;
                    captured.Add(reference.Local);
                    break;
                case IParameterReferenceOperation reference when !SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, method):
                    owned &= SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, owner) && reference.Parameter.RefKind == RefKind.None;
                    captured.Add(reference.Parameter);
                    break;
            }
        }
        SyntaxNode? region = local.Body ?? (SyntaxNode?)local.ExpressionBody?.Expression;
        if (!owned || !receiver && captured.Count == 0 || region == null ||
            RegionDataFlow.Analyze(model, region) is not { Succeeded: true } flow)
        { return default; }
        foreach (var variable in flow.WrittenInside)
        {
            if (!captured.Contains(variable))
            { continue; }
            if (method.IsAsync || method.RefKind != RefKind.None || !IsScalarCapture(variable))
            { return default; }
        }
        return [.. captured.OrderBy(static variable => variable.Locations.FirstOrDefault()?.SourceSpan.Start)];
    }

    internal static bool IsScalarCapture(ISymbol variable)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        return variable is ILocalSymbol local && CSharpOperationSemantics.IsScalar(local.Type) ||
            variable is IParameterSymbol parameter && CSharpOperationSemantics.IsScalar(parameter.Type);
    }

    private static bool LocalFunctionCaptures(IOperation body, IMethodSymbol target, ImmutableHashSet<IMethodSymbol>.Builder visited,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        target = target.OriginalDefinition;
        if (target.MethodKind != MethodKind.LocalFunction || !visited.Add(target))
        { return false; }
        return target.DeclaringSyntaxReferences.Length != 1 ||
            target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax declaration ||
            body.SemanticModel is not { } model || declaration.SyntaxTree != model.SyntaxTree ||
            model.GetOperation(declaration, cancellationToken) is not { } callee || Captures(callee, target, cancellationToken, visited);
    }
}
