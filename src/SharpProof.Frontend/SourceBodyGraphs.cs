using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

// The bodies the Total IR lowers and their control flow graphs.
internal static class SourceBodyGraphs
{
    // C# returns the entire declaration from a symbol reference. VB returns
    // its header, while the operations and CFG belong to the enclosing block.
    internal static SyntaxNode Declaration(IMethodSymbol method, SyntaxReference reference, CancellationToken cancellationToken)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        reference = RepositoryParameterGuard.NotNull(reference, nameof(reference));
        var syntax = reference.GetSyntax(cancellationToken);
        return syntax.Language == LanguageNames.VisualBasic && !method.IsAbstract && !method.IsExtern &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor or
                MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.UserDefinedOperator or MethodKind.Conversion &&
            syntax.Parent is { } block ? block : syntax;
    }

    // Declarations whose body the Total IR lowers: methods, operators,
    // accessors, expression-bodied properties, constructors and local
    // functions.
    internal static bool IsBodyDeclaration(SyntaxNode? declaration)
    {
        return declaration is MethodDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or
            AccessorDeclarationSyntax or ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } or
            ConstructorDeclarationSyntax or LocalFunctionStatementSyntax;
    }

    // Taking the address of a field on this or on the declaring type does not
    // read the field. A struct admits only its static fields. A generic
    // type's definition names its own field, so it needs no construction. An arbitrary receiver, index or call could run code or
    // fault while computing the address, so it needs a separate lowering.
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

    // The method a body declaration declares. An expression-bodied property or
    // indexer declares its getter by the arrow clause, and an anonymous
    // function declares no symbol of its own.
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

    // The control flow graph of a body declaration or anonymous function, or
    // null for an unsupported constructor chain, a local or anonymous
    // function with unbound captures, or an anonymous function in an expression tree.
    internal static ControlFlowGraph? CreateGraph(SyntaxNode declaration, IMethodSymbol method, SemanticModel model,
        CancellationToken cancellationToken, bool shareOwnerStorage = false, bool checkExpressionTree = true,
        TotalLoweringContext? anonymousContext = null)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        model = CompilationModelProvider.GetGraphModel(model, declaration, cancellationToken);
        try
        {
            switch (declaration)
            {
                // The CFG omits instance member initializers. The root lowerer
                // runs those before entering a direct constructor. For a struct,
                // implicit : this() zeroes the value before its initializers.
                case ConstructorDeclarationSyntax initialized when
                    method.ContainingType is { TypeKind: TypeKind.Struct } or { TypeKind: TypeKind.Class, IsRecord: false, BaseType.SpecialType: SpecialType.System_Object } &&
                    CSharpOperationSemantics.IsDirectObjectConstructor(method, true, cancellationToken) &&
                    !CSharpOperationSemantics.ChainsToThis(method, cancellationToken):
                    return ControlFlowGraph.Create(initialized, model, cancellationToken);
                // The this(...) call runs the terminal constructor's member initializers.
                case ConstructorDeclarationSyntax delegating when
                    method.ContainingType is { TypeKind: TypeKind.Struct } or { BaseType.SpecialType: SpecialType.System_Object } &&
                    CSharpOperationSemantics.ChainsToThis(method, cancellationToken) &&
                    CSharpOperationSemantics.IsDirectObjectConstructor(method, true, cancellationToken):
                    return ControlFlowGraph.Create(delegating, model, cancellationToken);
                case ConstructorDeclarationSyntax constructor:
                    return CSharpOperationSemantics.IsPlainConstructor(method, cancellationToken, allowSourceBase: true)
                        ? ControlFlowGraph.Create(constructor, model, cancellationToken) : null;
                case LocalFunctionStatementSyntax local:
                    if (model.GetOperation(local, cancellationToken) is not { } operation ||
                        !shareOwnerStorage && Captures(operation, method, cancellationToken))
                    { return null; }
                    var owner = local.Ancestors().FirstOrDefault(node => node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax ||
                        IsBodyDeclaration(node));
                    var ownerSymbol = owner == null ? null : model.GetDeclaredSymbol(owner, cancellationToken) as IMethodSymbol ??
                        (owner.Parent?.Parent is BasePropertyDeclarationSyntax property
                            ? (model.GetDeclaredSymbol(property, cancellationToken) as IPropertySymbol)?.GetMethod : null);
                    return owner is null or AnonymousFunctionExpressionSyntax || ownerSymbol == null ? null
                        : CreateGraph(owner, ownerSymbol, model, cancellationToken)?.GetLocalFunctionControlFlowGraph(method, cancellationToken);
                case AnonymousFunctionExpressionSyntax anonymous:
                    return CreateAnonymousFunctionGraph(anonymous, model, checkExpressionTree, anonymousContext, cancellationToken);
                default:
                    return ControlFlowGraph.Create(declaration, model, cancellationToken);
            }
        }
        catch (ArgumentException)
        { return null; }
    }

    // An anonymous function that captures nothing runs from its parameters
    // alone, as such a local function does. One converted to an expression
    // tree, or written inside one, is data rather than code that runs. Its
    // graph is part of the graph of the outermost body that contains it.
    private static ControlFlowGraph? CreateAnonymousFunctionGraph(AnonymousFunctionExpressionSyntax anonymous,
        SemanticModel model, bool checkExpressionTree, TotalLoweringContext? context, CancellationToken cancellationToken)
    {
        if ((checkExpressionTree && IsInExpressionTree(anonymous, model, cancellationToken)) ||
            model.GetOperation(anonymous, cancellationToken) is not IAnonymousFunctionOperation operation)
        { return null; }
        // A class instance is stable across invocations. The effect checker
        // can bind it as a trailing input and observe its heap writes. Never
        // extend this permission to a nested function or a quoted body.
        if (Captures(operation, operation.Symbol, cancellationToken))
        {
            if (context is not { AdmitsAnonymousFunction: true, Target.ContainingType.TypeKind: TypeKind.Class } ||
                !SymbolEqualityComparer.Default.Equals(context.Target, operation.Symbol) ||
                Captures(operation, operation.Symbol, cancellationToken, allowReceiver: true) ||
                !checkExpressionTree && IsInExpressionTree(anonymous, model, cancellationToken))
            { return null; }
            context.ModelReceiver();
            if (context.Receiver == null)
            { return null; }
        }
        IOperation root = operation;
        while (root.Parent is { } parent)
        { root = parent; }
        return FindAnonymousFunctionGraph(ControlFlowGraph.Create(root.Syntax, model, cancellationToken), anonymous, cancellationToken);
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

    // System.Linq.Expressions.Expression or a type derived from it.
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
        // Only a function whose syntax contains the anonymous function can
        // hold its graph.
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

    // A local function that reads an enclosing local, parameter or `this`, or
    // nests another function, does not run from its own parameters alone.
    // Neither does one that calls or takes a delegate to another local
    // function that does: that callee's captures are the caller's too.
    // A directly analyzed lambda can create another delegate if neither
    // lambda needs a frame. Check references against their lexical owners.
    private static bool Captures(IOperation body, IMethodSymbol method, CancellationToken cancellationToken,
        ImmutableHashSet<IMethodSymbol>.Builder? visited = null, bool allowReceiver = false)
    {
        if (visited is null)
        {
            visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
            visited.Add(method);
        }
        return body.Descendants().Any(operation => operation switch
        {
            ILocalReferenceOperation local => !OwnedByFunction(local, local.Local, method),
            IParameterReferenceOperation parameter => !OwnedByFunction(parameter, parameter.Parameter, method),
            // An object initializer's receiver and a property pattern's input
            // are not `this`, so a lambda may read them. A local function may
            // not: admitting one expands it into its callers, which can then
            // run out of work.
            IInstanceReferenceOperation instance => method.MethodKind != MethodKind.AnonymousFunction ||
                !allowReceiver && instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance,
            ILocalFunctionOperation => true,
            IAnonymousFunctionOperation nested => allowReceiver ||
                method is not { MethodKind: MethodKind.AnonymousFunction, ContainingSymbol: IMethodSymbol } ||
                nested.Syntax is not AnonymousFunctionExpressionSyntax,
            IInvocationOperation invocation => LocalFunctionCaptures(body, invocation.TargetMethod, visited, cancellationToken),
            IMethodReferenceOperation reference => LocalFunctionCaptures(body, reference.Method, visited, cancellationToken),
            _ => false
        });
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

    // A direct local call shares the owner's local and parameter variables.
    // A synchronous body can update a scalar cell in that frame. A nested
    // function, method group or call to a capturing sibling needs its own
    // storage and lifetime analysis.
    internal static ImmutableArray<ISymbol> SharedOwnerStorage(LocalFunctionStatementSyntax local, IMethodSymbol method, IMethodSymbol owner,
        SemanticModel model, CancellationToken cancellationToken, bool allowReceiver = false)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        // A by-reference parameter could alias a captured variable, and the
        // callee's copy of it is written back only on return, so a capture
        // read would miss the write.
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
