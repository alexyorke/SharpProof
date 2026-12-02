using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

// Converting a lambda or anonymous method to a delegate runs none of its body
// (C# specification, anonymous function conversions). The conversion makes a
// delegate: a non-capturing one is cached by the compiler in a static field,
// so only its first evaluation allocates; a capturing one is a new delegate
// on every evaluation, over a closure frame the compiler allocates when the
// scope of a captured variable is entered. The body runs only when the
// delegate is invoked, which is an unknown call.
//
// A captured variable is shared between the method and the closure. An
// unknown call can invoke a delegate or reflect into its target, so the owner
// must forget captured scalar facts after potentially writing calls. The
// existing admission checks still refuse source-function writes and aliases
// that are not modeled; owner writes remain visible to later invocations.
internal static class AnonymousFunctionCreation
{
    private const int MaximumWork = 4096;

    // Collect every owner-local slot any nested function may place in a
    // shared frame. Even an unreachable sibling can share a frame with a
    // converted delegate and expose its fields through Delegate.Target.
    // Default means that complete capture analysis was not possible.
    internal static ImmutableArray<ISymbol> OwnerCapturedStorage(IMethodSymbol owner, Compilation? compilation, Action spend,
        CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (compilation == null || owner.DeclaringSyntaxReferences.Length != 1 ||
            !compilation.ContainsSyntaxTree(owner.DeclaringSyntaxReferences[0].SyntaxTree))
        { return default; }
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        var remaining = MaximumWork;
        var hasFunction = false;
        foreach (var node in declaration.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend();
            if (--remaining < 0)
            { return default; }
            hasFunction |= node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;
        }
        if (!hasFunction)
        { return []; }
        // The body analysis includes unreachable siblings and nested local
        // functions. A constructor initializer is a separate region; its
        // lambdas can also capture constructor parameters.
        var body = declaration switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            ConstructorDeclarationSyntax constructor => (SyntaxNode?)constructor.Body ?? constructor.ExpressionBody?.Expression,
            OperatorDeclarationSyntax op => (SyntaxNode?)op.Body ?? op.ExpressionBody?.Expression,
            ConversionOperatorDeclarationSyntax conversion => (SyntaxNode?)conversion.Body ?? conversion.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            IndexerDeclarationSyntax indexer => indexer.ExpressionBody?.Expression,
            PropertyDeclarationSyntax property => property.ExpressionBody?.Expression,
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        if (body == null)
        { return default; }
        var regions = new List<SyntaxNode> { body };
        if (declaration is ConstructorDeclarationSyntax { Initializer: { } initializer })
        { regions.Add(initializer); }
        var captures = ImmutableArray.CreateBuilder<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DataFlowAnalysis? flow;
            try
            {
                flow = region switch
                {
                    StatementSyntax statement => model.AnalyzeDataFlow(statement),
                    ExpressionSyntax expression => model.AnalyzeDataFlow(expression),
                    ConstructorInitializerSyntax initializerRegion => model.AnalyzeDataFlow(initializerRegion),
                    _ => null
                };
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            { return default; }
            if (flow is not { Succeeded: true })
            { return default; }
            foreach (var capture in flow.CapturedInside)
            {
                cancellationToken.ThrowIfCancellationRequested();
                spend();
                if (capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
                    capture.ContainingSymbol is IMethodSymbol containing &&
                    SymbolEqualityComparer.Default.Equals(containing.OriginalDefinition, owner.OriginalDefinition) && seen.Add(capture))
                { captures.Add(capture); }
            }
        }
        return captures.ToImmutable();
    }

    // Without an earlier function or a ref/unsafe escape, the compiler's
    // owner frame cannot be observed until this final return creates its
    // delegate. Restrict the prelude further to avoid implicit cleanup or
    // deferred execution after the return expression.
    internal static bool IsUnexposedImmediateReturn(IDelegateCreationOperation creation, IMethodSymbol owner,
        Action? spend, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        if (owner.IsAsync || owner.MethodKind != MethodKind.Ordinary || owner.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not MethodDeclarationSyntax declaration ||
            declaration.Modifiers.Any(SyntaxKind.UnsafeKeyword) || creation.Target.Syntax is not AnonymousFunctionExpressionSyntax function)
        { return false; }
        var returned = declaration.ExpressionBody?.Expression;
        if (declaration.Body is { Statements.Count: > 0 } block)
        {
            if (block.Statements[block.Statements.Count - 1] is not ReturnStatementSyntax statement)
            { return false; }
            returned = statement.Expression;
            var remaining = MaximumWork;
            foreach (var prelude in block.Statements.Take(block.Statements.Count - 1))
            {
                foreach (var node in prelude.DescendantNodesAndSelf())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    spend?.Invoke();
                    if (--remaining < 0 || node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax or
                        RefExpressionSyntax or RefTypeSyntax or FixedStatementSyntax or UnsafeStatementSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax or
                        MakeRefExpressionSyntax or RefValueExpressionSyntax or InvocationExpressionSyntax or ObjectCreationExpressionSyntax or
                        ImplicitObjectCreationExpressionSyntax or UsingStatementSyntax or TryStatementSyntax or LockStatementSyntax or
                        AwaitExpressionSyntax or YieldStatementSyntax or ReturnStatementSyntax or GotoStatementSyntax ||
                        node is LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 } ||
                        node is ArgumentSyntax { RefKindKeyword.RawKind: not 0 } || node.IsKind(SyntaxKind.AddressOfExpression))
                    { return false; }
                }
            }
        }
        return returned is AnonymousFunctionExpressionSyntax && returned.SyntaxTree == function.SyntaxTree && returned.Span == function.Span;
    }

    // Null when the creation is not admitted; otherwise whether the delegate
    // captures (a fresh delegate each time) or not (a compiler-cached one).
    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return Captures(creation, compilation, cancellationToken, out _);
    }

    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken, out bool newShape)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        newShape = false;
        var (symbol, syntax) = creation.Target switch
        {
            IAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax),
            IFlowAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax),
            _ => default((IMethodSymbol?, SyntaxNode?))
        };
        // An expression tree is not a delegate: building one runs library code.
        if (symbol == null || syntax is not AnonymousFunctionExpressionSyntax expression || creation.Type?.TypeKind != TypeKind.Delegate ||
            compilation == null || !compilation.ContainsSyntaxTree(expression.SyntaxTree) ||
            symbol.ContainingSymbol is not IMethodSymbol owner || !IsAdmittedOwner(owner) ||
            owner.DeclaringSyntaxReferences.Length != 1)
        { return null; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        var remaining = MaximumWork;
        var usesThis = false;
        if (model.GetOperation(expression, cancellationToken) is not { } function)
        { return null; }
        foreach (var operation in function.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A non-static local function's captures are not the lambda's in
            // compiler data flow, yet calling one shares its frame. A static
            // local function cannot capture that storage; the lambda body
            // still runs as an unknown call when the delegate is invoked.
            if (--remaining < 0 || operation is ILocalFunctionOperation { Symbol.IsStatic: false } ||
                operation is IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction, TargetMethod.IsStatic: false } ||
                operation is IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction, Method.IsStatic: false })
            { return null; }
            if (operation is ILocalFunctionOperation { Symbol.IsStatic: true } or
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction, TargetMethod.IsStatic: true } or
                IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction, Method.IsStatic: true })
            { newShape = true; }
            if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            { usesThis = true; }
        }
        if (model.AnalyzeDataFlow(expression) is not { Succeeded: true } flow)
        { return null; }
        var captured = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        bool? primaryDelegateSafe = null;
        foreach (var capture in flow.CapturedInside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DeclaredWithin(capture, symbol))
            { continue; }
            if (capture is IParameterSymbol { IsThis: true })
            { usesThis = true; continue; }
            if (capture is IParameterSymbol parameter && IsPrimaryConstructorCapture(parameter, owner, symbol, cancellationToken))
            {
                primaryDelegateSafe ??= creation.Type is INamedTypeSymbol type && DelegateConstructionPolicy.HasSafeConstruction(type, cancellationToken);
                if (primaryDelegateSafe != true)
                { return null; }
                newShape = true;
                usesThis = true;
                continue;
            }
            if (capture is not (ILocalSymbol or IParameterSymbol) || !SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, owner))
            { return null; }
            captured.Add(capture);
        }
        // A constructor's receiver is its own fresh object; a delegate over
        // it would publish that object unseen.
        if (usesThis && owner.MethodKind == MethodKind.Constructor)
        { return null; }
        if (captured.Count != 0)
        {
            var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
            if (declaration.SyntaxTree != expression.SyntaxTree || model.GetOperation(declaration, cancellationToken) is not { } body)
            { return null; }
            foreach (var operation in body.Descendants())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return null; }
                var variable = operation switch
                {
                    ILocalReferenceOperation local => (ISymbol)local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null
                };
                if (variable != null && captured.Contains(variable) && WithinFunction(operation, body) && MayChange(operation, 0))
                { return null; }
            }
        }
        return usesThis || captured.Count != 0;
    }

    // A primary-constructor parameter used in an instance member is stored
    // on the class receiver, rather than in this method's local frame.
    private static bool IsPrimaryConstructorCapture(IParameterSymbol parameter, IMethodSymbol owner, IMethodSymbol function,
        CancellationToken cancellationToken)
    {
        if (owner.IsStatic || function.IsStatic || owner.ContainingType.TypeKind != TypeKind.Class ||
            parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ||
            !SymbolEqualityComparer.Default.Equals(constructor.ContainingType.OriginalDefinition, owner.ContainingType.OriginalDefinition) ||
            constructor.DeclaringSyntaxReferences.Length != 1)
        { return false; }
        return constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is ClassDeclarationSyntax { ParameterList: not null };
    }

    // Whether a method declares variables a closure frame holds: any of its
    // anonymous functions captures one of its own locals or parameters.
    // The compiler allocates that frame where the variable's scope begins,
    // whether or not the function is ever converted. A call the compiler
    // omits, such as one to a [Conditional] method, is removed before
    // closures are formed, so its lambdas hold no frame.
    internal static IOperation? FrameCapture(IOperation body, IMethodSymbol owner, Func<IOperation, bool>? elided, CancellationToken cancellationToken,
        Action? spend = null, bool includeAnonymous = true)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        if (body.SemanticModel is not { } model)
        { return null; }
        var remaining = MaximumWork;
        foreach (var node in body.Syntax.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is LocalFunctionStatementSyntax local &&
                !local.Modifiers.Any(static token => token.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword))
            {
                if (IsElided(local))
                { continue; }
                foreach (var child in local.DescendantNodesAndSelf())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    spend?.Invoke();
                    if (--remaining < 0)
                    { return model.GetOperation(local, cancellationToken) ?? body; }
                }
                DataFlowAnalysis? localFlow;
                try
                { localFlow = model.AnalyzeDataFlow(local); }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                { return model.GetOperation(local, cancellationToken) ?? body; }
                if (localFlow is not { Succeeded: true })
                { return model.GetOperation(local, cancellationToken) ?? body; }
                if (localFlow.CapturedInside.Any(capture => capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
                        SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, owner.OriginalDefinition)) &&
                    MayExposeLocalFrame())
                { return model.GetOperation(local, cancellationToken) ?? body; }
            }
            if (!includeAnonymous || node is not AnonymousFunctionExpressionSyntax expression)
            { continue; }
            spend?.Invoke();
            if (--remaining < 0)
            { return body; }
            var function = model.GetOperation(expression, cancellationToken);
            // A function inside an omitted call, at any depth, is removed with it.
            if (IsElided(expression))
            { continue; }
            // A failed analysis is taken to capture.
            if (model.AnalyzeDataFlow(expression) is not { Succeeded: true } flow ||
                flow.CapturedInside.Any(capture => capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
                    SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, owner.OriginalDefinition)))
            { return function ?? body; }
        }
        return null;

        // Directly called local functions can use a stack frame. A lambda or
        // a local-function method group may require a shared heap frame even
        // on a path where the conversion is not executed. An incomplete scan
        // conservatively retains the possible allocation.
        bool MayExposeLocalFrame()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in body.Syntax.DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                spend?.Invoke();
                if (--remaining < 0 || node is AnonymousFunctionExpressionSyntax or QueryExpressionSyntax or YieldStatementSyntax ||
                    node is LocalFunctionStatementSyntax localFunction && localFunction.Modifiers.Any(SyntaxKind.AsyncKeyword))
                { return true; }
                if (node is LocalFunctionStatementSyntax declaration)
                { names.Add(declaration.Identifier.ValueText); }
            }
            foreach (var node in body.Syntax.DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                spend?.Invoke();
                if (--remaining < 0)
                { return true; }
                if (node is SimpleNameSyntax name && names.Contains(name.Identifier.ValueText) &&
                    !(name.Parent is InvocationExpressionSyntax invocation && ReferenceEquals(invocation.Expression, name)))
                { return true; }
            }
            return false;
        }
        bool IsElided(SyntaxNode syntax)
        {
            return syntax.AncestorsAndSelf().OfType<AnonymousFunctionExpressionSyntax>().Any(enclosing =>
                model.GetOperation(enclosing, cancellationToken)?.Parent is IDelegateCreationOperation creation &&
                elided?.Invoke(creation) == true);
        }
    }

    private static bool IsAdmittedOwner(IMethodSymbol owner)
    {
        return owner.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or MethodKind.PropertyGet or MethodKind.PropertySet or
            MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation;
    }

    private static bool DeclaredWithin(ISymbol capture, IMethodSymbol function)
    {
        for (var container = capture.ContainingSymbol; container is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } nested;
            container = nested.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(nested, function))
            { return true; }
        }
        return false;
    }

    private static bool WithinFunction(IOperation operation, IOperation body)
    {
        for (var parent = operation.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
            { return true; }
        }
        return false;
    }

    // Whether a use of a variable can change it: a store, a by-reference use,
    // or a member of a mutable struct value reached through it.
    private static bool MayChange(IOperation use, int depth)
    {
        if (depth > 32 || use.Parent is not { } parent || use.Syntax.Parent is RefExpressionSyntax)
        { return true; }
        if (parent is IAssignmentOperation assignment && ReferenceEquals(assignment.Target, use) ||
            parent is IIncrementOrDecrementOperation or IAddressOfOperation ||
            parent is ISimpleAssignmentOperation { IsRef: true } ||
            parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } })
        { return true; }
        if (parent is IArgumentOperation argument)
        { return argument.Parameter is not { RefKind: RefKind.None or RefKind.In }; }
        // A dynamic call binds at run time and may take the argument by
        // reference; Roslyn gives its arguments no IArgumentOperation.
        if (parent is IDynamicInvocationOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation)
        { return true; }
        // A deconstruction stores into each element of its target tuple.
        if (parent is ITupleOperation)
        { return MayChange(parent, depth + 1); }
        if (use.Type is not { } type || type.IsReferenceType || IsImmutableValue(type))
        { return false; }
        return parent switch
        {
            IFieldReferenceOperation field when ReferenceEquals(field.Instance, use) => MayChange(field, depth + 1),
            IPropertyReferenceOperation property when ReferenceEquals(property.Instance, use) =>
                property.Property.GetMethod is not { IsReadOnly: true } || MayChange(property, depth + 1),
            IInvocationOperation invocation when ReferenceEquals(invocation.Instance, use) => !invocation.TargetMethod.IsReadOnly,
            IConversionOperation or IBinaryOperation or IUnaryOperation or IReturnOperation or IVariableInitializerOperation or
                ISimpleAssignmentOperation or IIsPatternOperation or IIsTypeOperation or IInterpolationOperation => false,
            IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation => false,
            _ => true
        };
    }

    private static bool IsImmutableValue(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsReadOnly: true } || type.TypeKind == TypeKind.Enum ||
            type.SpecialType is not SpecialType.None;
    }
}
