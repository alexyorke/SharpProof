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
                    var clause = InstanceInitializerClauses.MemberInitializerClause(reference.GetSyntax(cancellationToken));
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
            CSharpOperationSemantics.IsAdmittedReferenceReturnType(method.ReturnType) &&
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
                        CSharpOperationSemantics.IsDelegatingOpaqueStructConstructor(method, cancellationToken) ||
                        CSharpOperationSemantics.IsUnmodeledStructConstructor(method, cancellationToken)
                        ? ControlFlowGraph.Create(constructor, model, cancellationToken) : null;
                case LocalFunctionStatementSyntax local:
                    if (model.GetOperation(local, cancellationToken) is not { } operation ||
                        !shareOwnerStorage && Captures(operation, method, cancellationToken) &&
                            (standaloneContext == null || method.RefKind != RefKind.None ||
                                method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
                                local.DescendantNodes().Any(static node => node is YieldStatementSyntax) ||
                                !BindStableInputs(operation, method, model, standaloneContext, cancellationToken)))
                    { return null; }
                    return FindLocalFunctionGraph(ControlFlowGraph.Create(RootOperation(operation).Syntax, model, cancellationToken), method, cancellationToken);
                case AnonymousFunctionExpressionSyntax anonymous:
                    return CreateAnonymousFunctionGraph(anonymous, model, checkExpressionTree, standaloneContext, cancellationToken);
                default:
                    return ControlFlowGraph.Create(declaration, model, cancellationToken);
            }
        }
        catch (ArgumentException)
        { return null; }
    }

    private static IOperation RootOperation(IOperation operation)
    {
        var root = operation;
        while (root.Parent is { } parent)
        { root = parent; }
        return root;
    }

    private static ControlFlowGraph? CreateAnonymousFunctionGraph(AnonymousFunctionExpressionSyntax anonymous,
        SemanticModel model, bool checkExpressionTree, TotalLoweringContext? context, CancellationToken cancellationToken)
    {
        var quoted = IsInExpressionTree(anonymous, model, cancellationToken);
        if (quoted &&
                (checkExpressionTree || QuotedLambdaBody.Conversion(model, anonymous, cancellationToken) == null) ||
            model.GetOperation(anonymous, cancellationToken) is not IAnonymousFunctionOperation operation)
        { return null; }
        if (Captures(operation, operation.Symbol, cancellationToken, quoted: quoted) &&
            (context is not { AdmitsAnonymousFunction: true } ||
                !BindStableInputs(operation, operation.Symbol, model, context, cancellationToken, quoted)))
        { return null; }
        return FindAnonymousFunctionGraph(ControlFlowGraph.Create(RootOperation(operation).Syntax, model, cancellationToken), anonymous, cancellationToken);
    }

    // This is a standalone analysis. Inlined calls use the caller's actual frame
    // via shareOwnerStorage and must never manufacture independent inputs.
    private static bool BindStableInputs(IOperation operation, IMethodSymbol method, SemanticModel model,
        TotalLoweringContext context, CancellationToken cancellationToken, bool quoted = false)
    {
        var captures = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (method.IsStatic || !SymbolEqualityComparer.Default.Equals(context.Target, method) ||
            Captures(operation, method, cancellationToken, inputs: captures, quoted: quoted))
        { return false; }
        var owner = method.ContainingSymbol as IMethodSymbol;
        var needsReceiver = operation.Descendants().Any(static use => use is IInstanceReferenceOperation
            { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance });
        var boundCaptures = new List<ISymbol>();
        foreach (var variable in captures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (variable is IParameterSymbol primary && IsPrimaryConstructorRead(primary, method, operation, cancellationToken))
            {
                needsReceiver = true;
                continue;
            }
            var enclosing = FindEnclosingOwner(method, variable);
            if (enclosing == null || !StableCapture(variable, enclosing, model, cancellationToken))
            { return false; }
            boundCaptures.Add(variable);
        }
        if (needsReceiver)
        {
            if (method.ContainingType.TypeKind != TypeKind.Class)
            { return false; }
            context.ModelReceiver();
            if (context.Receiver == null)
            { return false; }
        }
        if (boundCaptures.Count != 0)
        {
            if (owner == null)
            { return false; }
            context.ModelCaptureInputs(owner, [.. boundCaptures.OrderBy(static symbol => symbol.Locations.FirstOrDefault()?.SourceSpan.Start)]);
        }
        return true;

        static IMethodSymbol? FindEnclosingOwner(IMethodSymbol current, ISymbol variable)
        {
            for (var enclosing = current.ContainingSymbol as IMethodSymbol; enclosing != null; enclosing = enclosing.ContainingSymbol as IMethodSymbol)
            {
                if (SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, enclosing))
                { return enclosing; }
            }
            return null;
        }

        static bool IsPrimaryConstructorRead(IParameterSymbol parameter, IMethodSymbol target, IOperation body, CancellationToken token)
        {
            if (parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType ||
                target.ContainingType.TypeKind != TypeKind.Class ||
                parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false } constructor ||
                !SymbolEqualityComparer.Default.Equals(constructor.ContainingType.OriginalDefinition, target.ContainingType.OriginalDefinition) ||
                constructor.DeclaringSyntaxReferences.Length != 1 ||
                constructor.DeclaringSyntaxReferences[0].GetSyntax(token) is not TypeDeclarationSyntax { ParameterList: not null } ||
                !(CSharpOperationSemantics.IsReferenceDomain(parameter.Type) || CSharpOperationSemantics.IsScalar(parameter.Type) ||
                    CSharpOperationSemantics.IsFloatingPoint(parameter.Type) ||
                    parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
                    parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }))
            { return false; }
            foreach (var use in body.Descendants().OfType<IParameterReferenceOperation>())
            {
                token.ThrowIfCancellationRequested();
                if (SymbolEqualityComparer.Default.Equals(use.Parameter, parameter) && AnonymousFunctionCreation.MayChange(use, 0))
                { return false; }
            }
            return true;
        }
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
            if (declaration is ConstructorDeclarationSyntax { Initializer: { } initializer } && !Unwritten(initializer))
            { return false; }
            var body = OwnerBodySyntax(declaration);
            return body != null && Unwritten(body) &&
                (parameter.Type is not ITypeParameterSymbol { IsReferenceType: false } || UnchangedInBody(parameter, body));
        }

        // Starting in C# 5, each iteration owns its own read-only variable.
        if (variable is ILocalSymbol { RefKind: RefKind.None, IsForEach: true } item &&
            model.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp5 })
        {
            if (!IsInputType(item.Type))
            { return false; }
            if (item.Type is not ITypeParameterSymbol { IsReferenceType: false })
            { return true; }
            var ownerBody = SingleOwnerBody(owner, cancellationToken);
            return ownerBody != null && UnchangedInBody(item, ownerBody);
        }

        if (variable is not ILocalSymbol { RefKind: RefKind.None, DeclaringSyntaxReferences.Length: 1 } localVariable ||
            !IsInputType(localVariable.Type))
        { return false; }

        var declaringSyntax = localVariable.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        // A local initializer is itself a write. Exclude that one assignment
        // while checking both its expression and the rest of the enclosing body.
        if (declaringSyntax is VariableDeclaratorSyntax
            {
                Initializer.Value: { } expression,
                Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax statement }
            })
        {
            if (RegionDataFlow.Analyze(model, statement) is not { Succeeded: true } flow ||
                flow.WrittenOutside.Contains(variable, SymbolEqualityComparer.Default) || !Unwritten(expression))
            { return false; }
            if (localVariable.Type is not ITypeParameterSymbol { IsReferenceType: false })
            { return true; }
            var ownerBody = SingleOwnerBody(owner, cancellationToken);
            return ownerBody != null && UnchangedInBody(localVariable, ownerBody);
        }

        if (declaringSyntax is CatchDeclarationSyntax { Parent: CatchClauseSyntax catchClause })
        {
            if (!Unwritten(catchClause.Block) || catchClause.Filter != null && !Unwritten(catchClause.Filter))
            { return false; }
            return localVariable.Type is not ITypeParameterSymbol { IsReferenceType: false } ||
                UnchangedInBody(localVariable, catchClause.Block) &&
                (catchClause.Filter == null || UnchangedInBody(localVariable, catchClause.Filter));
        }

        if (declaringSyntax is VariableDeclaratorSyntax { Initializer.Value: not null, Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax or UsingStatementSyntax } } ||
            declaringSyntax is SingleVariableDesignationSyntax designation && !IsInLoopHeader(designation))
        {
            var ownerBody = SingleOwnerBody(owner, cancellationToken);
            return ownerBody != null && UnwrittenLocalAfterBinding(localVariable, ownerBody, requireNoGoto: declaringSyntax is SingleVariableDesignationSyntax);
        }

        return false;

        bool Unwritten(SyntaxNode region)
        {
            return RegionDataFlow.Analyze(model, region) is { Succeeded: true } analysis &&
                !analysis.WrittenInside.Contains(variable, SymbolEqualityComparer.Default) &&
                !analysis.UnsafeAddressTaken.Contains(variable, SymbolEqualityComparer.Default);
        }

        bool UnchangedInBody(ISymbol symbol, SyntaxNode region)
        {
            if (model.GetOperation(region, cancellationToken) is not { } root)
            { return false; }
            var remaining = 4096;
            foreach (var operation in root.DescendantsAndSelf())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return false; }
                var referenced = operation switch
                {
                    ILocalReferenceOperation local => (ISymbol)local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null
                };
                if (referenced != null && SymbolEqualityComparer.Default.Equals(referenced, symbol) &&
                    AnonymousFunctionCreation.MayChange(operation, 0))
                { return false; }
            }
            return true;
        }

        bool UnwrittenLocalAfterBinding(ILocalSymbol local, SyntaxNode ownerBody, bool requireNoGoto)
        {
            if (RegionDataFlow.Analyze(model, ownerBody) is not { Succeeded: true } bodyFlow ||
                bodyFlow.UnsafeAddressTaken.Contains(local, SymbolEqualityComparer.Default))
            { return false; }
            var remaining = 4096;
            if (requireNoGoto)
            {
                foreach (var node in ownerBody.DescendantNodes())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (--remaining < 0 || node is GotoStatementSyntax or LabeledStatementSyntax)
                    { return false; }
                }
            }
            if (model.GetOperation(ownerBody, cancellationToken) is not { } root)
            { return false; }
            foreach (var operation in root.DescendantsAndSelf())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return false; }
                if (operation is ILocalReferenceOperation use &&
                    SymbolEqualityComparer.Default.Equals(use.Local, local) &&
                    use.Parent is not IDeclarationExpressionOperation &&
                    AnonymousFunctionCreation.MayChange(use, 0))
                { return false; }
            }
            return true;
        }

        static bool IsInLoopHeader(SyntaxNode designation)
        {
            for (var current = designation.Parent; current != null; current = current.Parent)
            {
                switch (current)
                {
                    case WhileStatementSyntax whileLoop when whileLoop.Condition.Span.Contains(designation.Span):
                    case DoStatementSyntax doLoop when doLoop.Condition.Span.Contains(designation.Span):
                    case ForStatementSyntax forLoop when !forLoop.Statement.Span.Contains(designation.Span):
                    case CommonForEachStatementSyntax forEach when !forEach.Statement.Span.Contains(designation.Span):
                        return true;
                    case MemberDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax:
                        return false;
                }
            }
            return false;
        }

        static bool IsInputType(ITypeSymbol type)
        {
            if (CompilerIdentityBridge.GetNullableUnderlyingType(type) is { } underlying)
            { return IsInputType(underlying); }
            return CSharpOperationSemantics.IsScalar(type) || CSharpOperationSemantics.IsReferenceDomain(type) ||
                CSharpOperationSemantics.IsFloatingPoint(type) ||
                type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
                type is INamedTypeSymbol { IsRefLikeType: false, IsReadOnly: true } named && CSharpOperationSemantics.IsValueDomain(named) ||
                type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable &&
                    IsInputType(nullable.TypeArguments[0]);
        }
    }

    private static SyntaxNode? SingleOwnerBody(IMethodSymbol owner, CancellationToken cancellationToken) =>
        owner.DeclaringSyntaxReferences.Length == 1
            ? OwnerBodySyntax(owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken))
            : null;

    private static SyntaxNode? OwnerBodySyntax(SyntaxNode declaration) => declaration switch
    {
        BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
        LocalFunctionStatementSyntax local => (SyntaxNode?)local.Body ?? local.ExpressionBody?.Expression,
        AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
        ArrowExpressionClauseSyntax arrow => arrow.Expression,
        AnonymousFunctionExpressionSyntax lambda => lambda.Body,
        _ => null
    };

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
        foreach (var flow in FlowAnonymousFunctions(graph, cancellationToken))
        {
            if (!flow.Syntax.Span.Contains(anonymous.Span))
            { continue; }
            var nested = graph!.GetAnonymousFunctionControlFlowGraph(flow, cancellationToken);
            return flow.Syntax == anonymous ? nested : FindAnonymousFunctionGraph(nested, anonymous, cancellationToken);
        }
        var owner = graph?.LocalFunctions.FirstOrDefault(local => local.DeclaringSyntaxReferences.Any(reference =>
            reference.SyntaxTree == anonymous.SyntaxTree && reference.Span.Contains(anonymous.Span)));
        return owner == null ? null
            : FindAnonymousFunctionGraph(graph!.GetLocalFunctionControlFlowGraph(owner, cancellationToken), anonymous, cancellationToken);
    }

    private static ControlFlowGraph? FindLocalFunctionGraph(ControlFlowGraph? graph, IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        if (graph == null)
        { return null; }
        var target = method.OriginalDefinition;
        var span = target.DeclaringSyntaxReferences.Length == 1 ? target.DeclaringSyntaxReferences[0] : null;
        foreach (var candidate in graph.LocalFunctions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, target))
            { return graph.GetLocalFunctionControlFlowGraph(candidate, cancellationToken); }
            if (span != null && candidate.DeclaringSyntaxReferences.Any(reference =>
                reference.SyntaxTree == span.SyntaxTree && reference.Span.Contains(span.Span)))
            { return FindLocalFunctionGraph(graph.GetLocalFunctionControlFlowGraph(candidate, cancellationToken), method, cancellationToken); }
        }
        if (span == null)
        { return null; }
        foreach (var flow in FlowAnonymousFunctions(graph, cancellationToken))
        {
            if (flow.Syntax.SyntaxTree == span.SyntaxTree && flow.Syntax.Span.Contains(span.Span))
            { return FindLocalFunctionGraph(graph.GetAnonymousFunctionControlFlowGraph(flow, cancellationToken), method, cancellationToken); }
        }
        return null;
    }

    private static IEnumerable<IFlowAnonymousFunctionOperation> FlowAnonymousFunctions(ControlFlowGraph? graph,
        CancellationToken cancellationToken)
    {
        if (graph == null)
        { yield break; }

        foreach (var block in graph.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<IOperation> operations = block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;
            foreach (var flow in operations.SelectMany(static operation => operation.DescendantsAndSelf()).OfType<IFlowAnonymousFunctionOperation>())
            { yield return flow; }
        }
    }

    private static bool Captures(IOperation body, IMethodSymbol method, CancellationToken cancellationToken,
        ImmutableHashSet<IMethodSymbol>.Builder? visited = null, HashSet<ISymbol>? inputs = null, bool quoted = false)
    {
        if (visited is null)
        {
            visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
            visited.Add(method);
        }
        var pending = new Stack<IOperation>();
        foreach (var child in body.ChildOperations)
        { pending.Push(child); }
        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = pending.Pop();
            switch (operation)
            {
                case ILocalFunctionOperation nestedLocal:
                    if (Captures(nestedLocal, nestedLocal.Symbol, cancellationToken, visited, inputs))
                    { return true; }
                    continue;
                // The validated quote contains another expression tree. Its
                // parameters belong to the projection, not the owner's frame.
                case IAnonymousFunctionOperation when quoted:
                    break;
                case IAnonymousFunctionOperation nested:
                    if (method is not { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, ContainingSymbol: IMethodSymbol } ||
                        nested.Syntax is not AnonymousFunctionExpressionSyntax ||
                        Captures(nested, nested.Symbol, cancellationToken, visited))
                    { return true; }
                    continue;
                case ILocalReferenceOperation local:
                    if (NeedsFrame(local, local.Local))
                    { return true; }
                    break;
                case IParameterReferenceOperation parameter:
                    if (NeedsFrame(parameter, parameter.Parameter))
                    { return true; }
                    break;
                case IInstanceReferenceOperation instance:
                    if (inputs == null && (method.MethodKind != MethodKind.AnonymousFunction ||
                        instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance))
                    { return true; }
                    break;
                case IInvocationOperation invocation:
                    if (InvokesCapturingLocal(invocation.TargetMethod))
                    { return true; }
                    break;
                case IMethodReferenceOperation reference:
                    if (InvokesCapturingLocal(reference.Method))
                    { return true; }
                    break;
            }
            foreach (var child in operation.ChildOperations)
            { pending.Push(child); }
        }
        return false;

        bool InvokesCapturingLocal(IMethodSymbol target) =>
            LocalFunctionCaptures(body, target, visited, cancellationToken);

        bool NeedsFrame(IOperation reference, ISymbol variable)
        {
            if (quoted ? DeclaredInProjection(variable, method) : OwnedByFunction(reference, variable, method, body))
            { return false; }
            if (inputs == null)
            { return true; }
            inputs.Add(variable);
            return false;
        }
    }

    private static bool DeclaredInProjection(ISymbol variable, IMethodSymbol method)
    {
        for (var owner = variable.ContainingSymbol as IMethodSymbol; owner?.MethodKind == MethodKind.AnonymousFunction;
            owner = owner.ContainingSymbol as IMethodSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(owner, method))
            { return true; }
        }
        return false;
    }

    // A capture is relative to the function being admitted (the walk's
    // body operation): a variable declared by that function or by any
    // function nested inside it is internal to that function's frame,
    // wherever the reference sits in the operation tree. Only a variable
    // of an enclosing function outside the admitted function is an
    // external capture. The ancestor walk stops at the admitted body so
    // that admitting a nested function on its own still treats the outer
    // function's variables as external. C# captures variables by reference
    // to their hoisted cell, so internality is decided by the declaring
    // function, not by the innermost function that reads the variable.
    private static bool OwnedByFunction(IOperation reference, ISymbol variable, IMethodSymbol method, IOperation body)
    {
        for (var parent = reference.Parent; parent != null; parent = parent.Parent)
        {
            var enclosing = parent switch
            {
                ILocalFunctionOperation local => local.Symbol,
                IAnonymousFunctionOperation anonymous => anonymous.Symbol,
                _ => null
            };
            if (enclosing != null && SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, enclosing))
            { return true; }
            if (ReferenceEquals(parent, body))
            { break; }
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
        var cache = new Dictionary<IMethodSymbol, (ImmutableArray<ISymbol> Captures, bool Receiver)>(SymbolEqualityComparer.Default);
        var active = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { method.OriginalDefinition };
        return SharedOwnerStorageCore(local, method, owner, model, cancellationToken, allowReceiver, cache, active).Captures;
    }

    // C# captures variables, not values: a reference inside a nested or
    // sibling local function to an enclosing variable denotes the same
    // hoisted display-class cell as a direct reference in the enclosing
    // body. Sharing therefore follows the declaring function of each
    // captured variable through nested bodies and through calls to local
    // functions of the same enclosing body, instead of stopping at the
    // first nested function. A write through a nested function is a write
    // to that cell, so it must pass the writable check below exactly as a
    // direct write does; a sibling's own core call applies the same check
    // to the sibling's writes before its captures are unioned here.
    private static (ImmutableArray<ISymbol> Captures, bool Receiver) SharedOwnerStorageCore(
        LocalFunctionStatementSyntax local, IMethodSymbol method, IMethodSymbol owner,
        SemanticModel model, CancellationToken cancellationToken, bool allowReceiver,
        Dictionary<IMethodSymbol, (ImmutableArray<ISymbol> Captures, bool Receiver)> cache,
        HashSet<IMethodSymbol> active)
    {
        if (method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            model.GetOperation(local, cancellationToken) is not { } body)
        { return (default, false); }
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
                case IInstanceReferenceOperation:
                    return (default, false);
                case ILocalFunctionOperation or IAnonymousFunctionOperation:
                    // Nested bodies are visited by this walk; classifying each
                    // reference by its declaring function (below) decides
                    // whether it is internal, shared, or foreign.
                    break;
                case IMethodReferenceOperation methodReference:
                    if (methodReference.Method.MethodKind != MethodKind.LocalFunction ||
                        !UnionLocalCaptures(methodReference.Method))
                    { return (default, false); }
                    break;
                case IInvocationOperation invocation when invocation.TargetMethod.MethodKind == MethodKind.LocalFunction:
                    if (!UnionLocalCaptures(invocation.TargetMethod))
                    { return (default, false); }
                    break;
                case ILocalReferenceOperation reference when !OwnedByFunction(reference, reference.Local, method, body):
                    if (!Classify(reference, reference.Local, reference.Local.RefKind))
                    { return (default, false); }
                    break;
                case IParameterReferenceOperation reference when !OwnedByFunction(reference, reference.Parameter, method, body):
                    if (!Classify(reference, reference.Parameter, reference.Parameter.RefKind))
                    { return (default, false); }
                    break;
            }
        }
        SyntaxNode? region = OwnerBodySyntax(local);
        if (!owned || !receiver && captured.Count == 0 || region == null ||
            RegionDataFlow.Analyze(model, region) is not { Succeeded: true } flow)
        { return (default, false); }
        foreach (var variable in flow.WrittenInside)
        {
            if (!captured.Contains(variable))
            { continue; }
            if (method.IsAsync || method.RefKind != RefKind.None || !IsSharedWritableCapture(variable))
            { return (default, false); }
        }
        return ([.. captured.OrderBy(static variable => variable.Locations.FirstOrDefault()?.SourceSpan.Start)], receiver);

        bool Classify(IOperation reference, ISymbol variable, RefKind refKind)
        {
            owned &= IsSharedStorage(variable, owner, method) && refKind == RefKind.None;
            captured.Add(variable);
            return !NestedWriteForbidden(reference, variable, body);
        }

        bool UnionLocalCaptures(IMethodSymbol target)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var original = target.OriginalDefinition;
            if (cache.TryGetValue(original, out var cached))
            {
                Union(cached);
                return true;
            }
            if (!active.Add(original))
            { return true; }
            if (original.DeclaringSyntaxReferences.Length != 1 ||
                original.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax sibling ||
                sibling.SyntaxTree != model.SyntaxTree)
            { return false; }
            var result = SharedOwnerStorageCore(sibling, original, owner, model, cancellationToken, allowReceiver, cache, active);
            active.Remove(original);
            if (!result.Captures.IsDefault)
            {
                cache[original] = result;
                Union(result);
                return true;
            }
            var capturesVisited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
            capturesVisited.Add(method);
            if (LocalFunctionCaptures(body, original, capturesVisited, cancellationToken))
            { return false; }
            // The sibling captures nothing external; remember that so a
            // second call path (a diamond) unions the same empty result.
            cache[original] = ([], false);
            return true;

            void Union((ImmutableArray<ISymbol> Captures, bool Receiver) shared)
            {
                foreach (var variable in shared.Captures)
                {
                    // A local nested inside this function captures this
                    // function's own cells; those stay internal here.
                    if (!SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, method))
                    { captured.Add(variable); }
                }
                receiver |= shared.Receiver;
            }
        }
    }

    private static bool IsSharedStorage(ISymbol variable, IMethodSymbol owner, IMethodSymbol method)
    {
        if (SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, owner))
        { return true; }
        // A nested local function shares cells with every lexically
        // enclosing function: its display class is rooted at the outermost
        // enclosing function declaring the variable, and each intervening
        // frame chains to that frame, so any ancestor's cell is the same cell.
        for (var enclosing = method.ContainingSymbol as IMethodSymbol; enclosing != null; enclosing = enclosing.ContainingSymbol as IMethodSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, enclosing))
            { return true; }
        }
        return false;
    }

    private static bool NestedWriteForbidden(IOperation reference, ISymbol variable, IOperation body)
    {
        if (!AnonymousFunctionCreation.MayChange(reference, 0))
        { return false; }
        var nested = false;
        var asyncOrRef = false;
        for (var parent = reference.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            var function = parent switch
            {
                ILocalFunctionOperation local => local.Symbol,
                IAnonymousFunctionOperation anonymous => anonymous.Symbol,
                _ => null
            };
            if (function == null)
            { continue; }
            nested = true;
            asyncOrRef |= function.IsAsync || function.RefKind != RefKind.None;
        }
        return nested && (!IsSharedWritableCapture(variable) || asyncOrRef);
    }

    internal static bool IsScalarCapture(ISymbol variable)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        return variable is ILocalSymbol local && CSharpOperationSemantics.IsScalar(local.Type) ||
            variable is IParameterSymbol parameter && CSharpOperationSemantics.IsScalar(parameter.Type);
    }

    // A synchronous local function sharing owner storage may write a captured
    // integer/bool scalar cell, a captured IEEE float/double local, a captured
    // decimal local, or a captured reference-domain local. Parameters keep
    // their separate rules.
    internal static bool IsSharedWritableCapture(ISymbol variable)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        return IsScalarCapture(variable) ||
            variable is ILocalSymbol local && IsSharedWritableLocalType(local.Type);
    }

    private static bool IsSharedWritableLocalType(ITypeSymbol type)
    {
        return CSharpOperationSemantics.IsIeeeFloatingPoint(type) ||
            type.SpecialType == SpecialType.System_Decimal ||
            CSharpOperationSemantics.IsReferenceDomain(type);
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
