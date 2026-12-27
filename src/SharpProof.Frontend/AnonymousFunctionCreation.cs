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
// must forget captured scalar facts after potentially writing calls. A lambda
// may therefore write a captured scalar; the existing admission checks still
// refuse local-function writes and aliases that are not modeled. Owner writes
// remain visible to later invocations.
internal static partial class AnonymousFunctionCreation
{
    private const int MaximumWork = 4096;

    // Collect every owner-local slot any nested function may place in a
    // shared frame. Even an unreachable sibling can share a frame with a
    // converted delegate and expose its fields through Delegate.Target.
    // Default means that complete capture analysis was not possible.
    // With `nested`, also the captured locals that functions inside the owner declare.
    internal static ImmutableArray<ISymbol> OwnerCapturedStorage(IMethodSymbol owner, Compilation? compilation, Action spend,
        CancellationToken cancellationToken, bool nested = false)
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
            hasFunction |= node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax;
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
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            AnonymousFunctionExpressionSyntax anonymous when owner.ContainingSymbol is IMethodSymbol => anonymous.Body,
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
            // A region is a body (a statement or an expression) or a constructor
            // initializer. Roslyn reports one it cannot analyze through Succeeded.
            var flow = RegionDataFlow.Analyze(model, region);
            if (flow is not { Succeeded: true })
            { return default; }
            foreach (var capture in flow.CapturedInside)
            {
                cancellationToken.ThrowIfCancellationRequested();
                spend();
                if (capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
                    capture.ContainingSymbol is IMethodSymbol containing &&
                    (nested || SymbolEqualityComparer.Default.Equals(containing.OriginalDefinition, owner.OriginalDefinition)) && seen.Add(capture))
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

    // Whether the owner never reads its reference-valued captured storage
    // once a delegate over its frame can exist. The frame is reachable only
    // through such delegates, so before the first function conversion in
    // execution order no callback, reflection or delegate invocation can
    // replace a frame field. Without loops, jumps, inlined local functions,
    // implicit cleanup or ref aliases, every owner read whose text ends
    // before the first function executes before it, and the facts the
    // frontend derived for that storage are then still current. An await
    // does not reorder the method's own statements, so this holds in an
    // async method too. Scalar
    // cells are forgotten after writes instead; see InvalidateReferenceInputs.
    internal static bool ReferenceStorageUnreadAfterExposure(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation? compilation,
        Action spend, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (storage.IsDefault)
        { return false; }
        var references = new HashSet<ISymbol>(storage.Where(static symbol => !CSharpOperationSemantics.IsScalar(
            symbol switch { ILocalSymbol local => local.Type, IParameterSymbol parameter => parameter.Type, _ => null })), SymbolEqualityComparer.Default);
        return StorageUnreadAfterExposure(owner, references, storage, compilation, spend, cancellationToken, allowDelegateLocal: true);
    }

    internal static bool StorageUnreadAfterExposure(IMethodSymbol owner, IReadOnlyCollection<ISymbol> watched, ImmutableArray<ISymbol> storage,
        Compilation? compilation, Action? spend, CancellationToken cancellationToken, bool allowDelegateLocal = false)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        watched = RepositoryParameterGuard.NotNull(watched, nameof(watched));
        if (storage.IsDefault || compilation == null || !IsAdmittedOwner(owner) ||
            owner.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            !compilation.ContainsSyntaxTree(owner.DeclaringSyntaxReferences[0].SyntaxTree))
        { return false; }
        var target = watched as HashSet<ISymbol> ?? new HashSet<ISymbol>(watched, SymbolEqualityComparer.Default);
        if (target.Count == 0)
        { return true; }
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        // A constructor initializer runs before the body and may already
        // convert a function, so its order is not the text's.
        if (declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword))
        { return false; }
        var body = declaration switch
        {
            BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        if (body == null)
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        var allStorage = new HashSet<ISymbol>(storage, SymbolEqualityComparer.Default);
        var remaining = MaximumWork;
        var exposure = int.MaxValue;
        SyntaxNode? exposedBy = null;
        SyntaxNode? exposedAt = null;
        foreach (var node in body.DescendantNodesAndSelf(node => node == body || node is not AnonymousFunctionExpressionSyntax))
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend?.Invoke();
            if (--remaining < 0 ||
                node is LocalFunctionStatementSyntax local && !local.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                node is GotoStatementSyntax or LabeledStatementSyntax or YieldStatementSyntax or
                    LockStatementSyntax or FixedStatementSyntax or UnsafeStatementSyntax or
                    RefExpressionSyntax or RefTypeSyntax or MakeRefExpressionSyntax or RefValueExpressionSyntax or
                    PointerTypeSyntax or FunctionPointerTypeSyntax ||
                node.IsKind(SyntaxKind.AddressOfExpression) ||
                node is UsingStatementSyntax { Declaration: { } usingDeclaration } && DeclaresWatched(usingDeclaration) ||
                node is LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0, Declaration: var localUsing } && DeclaresWatched(localUsing))
            { return false; }
            if (node is not (AnonymousFunctionExpressionSyntax or QueryExpressionSyntax))
            { continue; }
            // A function that captures no owner local or parameter does not
            // reference the owner's closure frame and cannot expose it.
            if (RegionDataFlow.Analyze(model, node) is { Succeeded: true } nodeFlow &&
                !nodeFlow.CapturedInside.Any(allStorage.Contains))
            { continue; }
            // A delegate that initializes a local is reachable only through
            // that local until the local is first read.
            SyntaxNode at = node;
            if (allowDelegateLocal && node is AnonymousFunctionExpressionSyntax && DelegateLocal(node) is { } holder)
            {
                at = body;
                foreach (var name in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    spend?.Invoke();
                    if (--remaining < 0)
                    { return false; }
                    // Retain the first ordinary read, but a later filter can
                    // run before that read when it is in a finally block.
                    if (name.Identifier.ValueText == holder.Name &&
                        SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, cancellationToken).Symbol, holder))
                    {
                        if (name.FirstAncestorOrSelf<CatchFilterClauseSyntax>() != null)
                        { return false; }
                        if (at == body)
                        { at = name; }
                    }
                }
                if (at == body)
                { continue; }
            }
            // A filter runs during exception search. It can expose a captured
            // reference before a lexically earlier finally reads that reference.
            if (at.FirstAncestorOrSelf<CatchFilterClauseSyntax>() != null)
            { return false; }
            if (at.SpanStart < exposure)
            {
                exposure = at.SpanStart;
                exposedBy = node;
                exposedAt = at;
            }
        }
        // A function exposed inside a loop is exposed before the loop's next
        // iteration repeats earlier reads in that loop. Only the first exposure
        // matters: a loop around a later one lies wholly after it.
        var exposureLoop = exposedBy == null ? null : OutermostLoop(exposedBy) ?? OutermostLoop(exposedAt!);
        if (model.GetOperation(body, cancellationToken) is not { } root)
        { return false; }
        foreach (var operation in root.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend?.Invoke();
            if (--remaining < 0)
            { return false; }
            var variable = operation switch
            {
                ILocalReferenceOperation local => (ISymbol)local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null
            };
            if (variable == null || !target.Contains(variable) || WithinFunction(operation, root))
            { continue; }
            if (operation.Syntax.Span.End > exposure ||
                exposureLoop != null && exposureLoop.Span.Contains(operation.Syntax.Span) ||
                operation.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None })
            { return false; }
        }
        return true;

        bool DeclaresWatched(VariableDeclarationSyntax variables)
        {
            return variables.Variables.Any(variable =>
                model.GetDeclaredSymbol(variable, cancellationToken) is not { } declared || target.Contains(declared));
        }

        SyntaxNode? OutermostLoop(SyntaxNode node)
        {
            return node.Ancestors().TakeWhile(ancestor => ancestor != body).LastOrDefault(static ancestor =>
                ancestor is ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax or
                    WhileStatementSyntax or DoStatementSyntax);
        }

        // The local whose declaration's sole initializer is this function,
        // directly or as the argument of a delegate constructor.
        ILocalSymbol? DelegateLocal(SyntaxNode function)
        {
            var value = function;
            while (value.Parent is ParenthesizedExpressionSyntax)
            { value = value.Parent; }
            if (value.Parent is ArgumentSyntax { RefKindKeyword.RawKind: 0, NameColon: null, Parent: ArgumentListSyntax { Arguments.Count: 1, Parent: BaseObjectCreationExpressionSyntax creation } } &&
                creation.Initializer == null && model.GetTypeInfo(creation, cancellationToken).Type?.TypeKind == TypeKind.Delegate)
            {
                value = creation;
                while (value.Parent is ParenthesizedExpressionSyntax)
                { value = value.Parent; }
            }
            return value.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } &&
                declarator.Parent is VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax { UsingKeyword.RawKind: 0 } } &&
                model.GetDeclaredSymbol(declarator, cancellationToken) is ILocalSymbol { RefKind: RefKind.None } holder &&
                holder.Type.TypeKind == TypeKind.Delegate
                ? holder : null;
        }
    }

    // Null when the creation is not admitted; otherwise whether the delegate
    // captures (a fresh delegate each time) or not (a compiler-cached one).
    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return Captures(creation, compilation, cancellationToken, out _, out _, out var unreadWrites) is { } captures && unreadWrites.IsEmpty
            ? captures : null;
    }

    // writesCaptures is set when a lambda may change a captured variable, which
    // the caller admits only where every captured cell is forgotten or unread.
    // unreadWrites lists captured variables whose lambda writes rely on the
    // owner never referencing them after exposure.
    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken,
        out bool newShape, out bool writesCaptures, out ImmutableArray<ISymbol> unreadWrites)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        newShape = false;
        writesCaptures = false;
        unreadWrites = ImmutableArray<ISymbol>.Empty;
        var (symbol, syntax, original) = creation.Target switch
        {
            IAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax, anonymous),
            IFlowAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax, (IAnonymousFunctionOperation?)null),
            _ => default
        };
        return creation.Type is { TypeKind: TypeKind.Delegate } delegateType
            ? Captures(symbol, syntax, original, delegateType, compilation, cancellationToken, ref newShape, ref writesCaptures, ref unreadWrites)
            : null;
    }

    // The same answer for a lambda converted to an expression tree. The tree
    // holds the captured storage as a delegate's target does: later code can
    // read it, and reflection can write it. So the rules for a delegate's
    // captures apply to it.
    internal static bool? Captures(IConversionOperation tree, Compilation? compilation, CancellationToken cancellationToken)
    {
        tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
        var (symbol, syntax, original) = tree.Operand switch
        {
            IAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax, anonymous),
            IFlowAnonymousFunctionOperation anonymous => (anonymous.Symbol, anonymous.Syntax, (IAnonymousFunctionOperation?)null),
            _ => default
        };
        if (tree.OperatorMethod != null || !SourceBodyGraphs.IsExpressionType(tree.Type))
        { return null; }
        var newShape = false;
        var writesCaptures = false;
        var unreadWrites = ImmutableArray<ISymbol>.Empty;
        var captures = Captures(symbol, syntax, original, delegateType: null, compilation, cancellationToken, ref newShape, ref writesCaptures, ref unreadWrites);
        // An expression tree cannot assign, and a write by other code of the
        // method to a capture is not one the tree makes.
        return writesCaptures ? null : captures;
    }

    // delegateType is null for an expression tree.
    private static bool? Captures(IMethodSymbol? symbol, SyntaxNode? syntax, IAnonymousFunctionOperation? original,
        ITypeSymbol? delegateType, Compilation? compilation,
        CancellationToken cancellationToken, ref bool newShape, ref bool writesCaptures, ref ImmutableArray<ISymbol> unreadWrites)
    {
        ExpressionSyntax? expression = syntax is AnonymousFunctionExpressionSyntax anonymousSyntax
            ? anonymousSyntax
            : syntax == null ? null : OutermostQuery(syntax);
        if (symbol == null || expression == null ||
            compilation == null || !compilation.ContainsSyntaxTree(expression.SyntaxTree) ||
            symbol.ContainingSymbol is not IMethodSymbol owner || owner.DeclaringSyntaxReferences.Length != 1)
        { return null; }
        var nestedDelegate = delegateType != null && expression is AnonymousFunctionExpressionSyntax &&
            owner is { MethodKind: MethodKind.AnonymousFunction, ContainingSymbol: IMethodSymbol };
        if (!nestedDelegate && !IsAdmittedOwner(owner))
        { return null; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        var remaining = MaximumWork;
        var usesThis = false;
        var isQuery = expression is QueryExpressionSyntax;
        // An explicit lambda's syntax always has an operation. A query-synthesized
        // flow anonymous function is matched by symbol in its query's tree.
        IOperation function;
        if (!isQuery)
        {
            function = model.GetOperation(expression, cancellationToken)!;
        }
        else if (original != null)
        {
            function = original;
        }
        else
        {
            IAnonymousFunctionOperation? found = null;
            foreach (var operation in model.GetOperation(expression, cancellationToken)!.Descendants())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return null; }
                if (operation is IAnonymousFunctionOperation anonymous && SymbolEqualityComparer.Default.Equals(anonymous.Symbol, symbol))
                { found = anonymous; break; }
            }
            function = found!;
        }
        HashSet<ISymbol>? queryReferenced = null;
        foreach (var operation in function.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A non-static local function declared outside this lambda can hide
            // captures from compiler data flow, yet calling one shares its
            // frame. A static local function or one declared inside this lambda
            // cannot hide owner captures; the lambda body still runs only when
            // the delegate is invoked.
            if (--remaining < 0 ||
                operation is ILocalFunctionOperation { Symbol: { IsStatic: false } localFunction } && !DeclaredWithin(localFunction, symbol) ||
                operation is IInvocationOperation { TargetMethod: { MethodKind: MethodKind.LocalFunction, IsStatic: false } invokedLocal } && !DeclaredWithin(invokedLocal, symbol) ||
                operation is IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } referencedLocal } && !DeclaredWithin(referencedLocal, symbol))
            { return null; }
            if (operation is ILocalFunctionOperation or
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } or
                IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction })
            { newShape = true; }
            if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            { usesThis = true; }
            if (isQuery && !IsInsideNameOf(operation, function))
            {
                if (operation is ILocalReferenceOperation { Local.IsConst: false } local)
                { (queryReferenced ??= new(SymbolEqualityComparer.Default)).Add(local.Local); }
                else if (operation is IParameterReferenceOperation parameter)
                { (queryReferenced ??= new(SymbolEqualityComparer.Default)).Add(parameter.Parameter); }
            }
        }
        var flow = RegionDataFlow.Analyze(model, expression)!;
        var captured = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        bool? primaryDelegateSafe = null;
        foreach (var capture in flow.CapturedInside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DeclaredWithin(capture, symbol))
            { continue; }
            if (isQuery && (capture is IParameterSymbol { IsThis: true } || queryReferenced?.Contains(capture) != true))
            { continue; }
            if (capture is IParameterSymbol { IsThis: true })
            { usesThis = true; continue; }
            if (capture is IParameterSymbol parameter && IsPrimaryConstructorCapture(parameter, owner, symbol, cancellationToken))
            {
                primaryDelegateSafe ??= delegateType == null ||
                    delegateType is INamedTypeSymbol type && DelegateConstructionPolicy.HasSafeConstruction(type, cancellationToken);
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
        // A directly analyzed lambda has no modeled enclosing frame. Its
        // nested delegate must be independent of the receiver and storage.
        if (!flow.Succeeded || usesThis && owner.MethodKind == MethodKind.Constructor ||
            nestedDelegate && (usesThis || captured.Count != 0))
        { return null; }
        if (captured.Count != 0)
        {
            var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
            var body = declaration.SyntaxTree == expression.SyntaxTree ? model.GetOperation(declaration, cancellationToken) : null;
            // Without the owner's body here to scan, a capture may change anywhere.
            var writes = false;
            HashSet<ISymbol>? unread = null;
            if (body == null || body.Descendants().Any(operation =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var variable = operation switch
                {
                    ILocalReferenceOperation local => (ISymbol)local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null
                };
                if (--remaining < 0)
                { return true; }
                if (variable == null || !captured.Contains(variable) || !WithinFunction(operation, body) || !MayChange(operation, 0))
                { return false; }
                if (!WithinAnonymousFunction(operation, body))
                { return true; }
                writes = true;
                if (!IsScalarLambdaWrite(operation, variable, body))
                { (unread ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(variable); }
                return false;
            }))
            { return null; }
            writesCaptures = writes;
            if (unread != null)
            {
                newShape = true;
                unreadWrites = unread.ToImmutableArray();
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
        // An operation without a model has no syntax to inspect.
        var model = body.SemanticModel!;
        // The scan below spends work and reports only for a function it finds. The functions a
        // body declares are a fact of its syntax alone, which every frame and attempt that
        // lowers the body would otherwise walk again. A body with none is settled at once.
        var kinds = body.SemanticModel == null
            ? s_noFunctions
            : body.Syntax.Span.Length <= 512
                ? FunctionKindsIn(body.Syntax)
                : s_functionKinds.GetValue(body.Syntax, FunctionKindsIn);
        if (!kinds.CapturesFrame && (!includeAnonymous || !kinds.Anonymous))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        var remaining = MaximumWork;
        foreach (var node in kinds.Functions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is LocalFunctionStatementSyntax local &&
                !local.Modifiers.Any(SyntaxKind.StaticKeyword))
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
                var localFlow = RegionDataFlow.Analyze(model, local)!;
                if (!localFlow.Succeeded || localFlow.CapturedInside.Any(capture => capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
                        SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, owner.OriginalDefinition)) &&
                    MayExposeLocalFrame())
                { return model.GetOperation(local, cancellationToken) ?? body; }
            }
            if (!includeAnonymous || node is not (AnonymousFunctionExpressionSyntax or QueryExpressionSyntax))
            { continue; }
            var expression = (ExpressionSyntax)node;
            spend?.Invoke();
            if (--remaining < 0)
            { return body; }
            var function = model.GetOperation(expression, cancellationToken);
            // A function inside an omitted call, at any depth, is removed with it.
            if (IsElided(expression))
            { continue; }
            // A failed analysis is taken to capture.
            if (RegionDataFlow.Analyze(model, expression) is not { Succeeded: true } flow ||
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

    // A syntax node is immutable. The kinds of function a body declares are a fact of
    // the node alone, whichever frame or attempt asks.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxNode, FunctionKinds> s_functionKinds = new();

    private static readonly FunctionKinds s_noFunctions = new();

    private sealed class FunctionKinds
    {
        // The functions a frame may hold captured storage for, in document order: every
        // local function that is not static and every lambda or anonymous method.
        internal ImmutableArray<SyntaxNode> Functions = ImmutableArray<SyntaxNode>.Empty;

        // A local function that is not static.
        internal bool CapturesFrame;

        // A lambda or anonymous method.
        internal bool Anonymous;
    }

    private static FunctionKinds FunctionKindsIn(SyntaxNode syntax)
    {
        ImmutableArray<SyntaxNode>.Builder? functions = null;
        var capturesFrame = false;
        var anonymous = false;
        foreach (var node in syntax.DescendantNodes())
        {
            if (node is LocalFunctionStatementSyntax local &&
                !local.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                capturesFrame = true;
                (functions ??= ImmutableArray.CreateBuilder<SyntaxNode>()).Add(node);
            }
            else if (node is AnonymousFunctionExpressionSyntax or QueryExpressionSyntax)
            {
                anonymous = true;
                (functions ??= ImmutableArray.CreateBuilder<SyntaxNode>()).Add(node);
            }
        }
        if (functions == null)
        { return s_noFunctions; }
        return new FunctionKinds
        {
            Functions = functions.ToImmutable(),
            CapturesFrame = capturesFrame,
            Anonymous = anonymous
        };
    }

    private static QueryExpressionSyntax? OutermostQuery(SyntaxNode syntax)
    {
        QueryExpressionSyntax? query = null;
        for (SyntaxNode? current = syntax; current is not (null or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax); current = current.Parent)
        {
            if (current is QueryExpressionSyntax candidate)
            { query = candidate; }
        }
        return query;
    }

    private static bool IsInsideNameOf(IOperation operation, IOperation root)
    {
        for (var parent = operation.Parent; parent != null && !ReferenceEquals(parent, root); parent = parent.Parent)
        {
            if (parent is INameOfOperation)
            { return true; }
        }
        return false;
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

    private static bool WithinAnonymousFunction(IOperation operation, IOperation body)
    {
        for (var parent = operation.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation)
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
            IConversionOperation or IBinaryOperation or IUnaryOperation or ICoalesceOperation or IReturnOperation or IVariableInitializerOperation or
                ISimpleAssignmentOperation or IIsPatternOperation or IIsTypeOperation or IInterpolationOperation or
                IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation => false,
            _ => true
        };
    }

    private static bool IsImmutableValue(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsReadOnly: true } || type.TypeKind == TypeKind.Enum ||
            type.SpecialType is not SpecialType.None ||
            type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    }
}
