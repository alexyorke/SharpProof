using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    internal const int MaximumWork = 4096;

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
        var body = declaration switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            ConstructorDeclarationSyntax constructor => (SyntaxNode?)constructor.Body ?? constructor.ExpressionBody?.Expression,
            OperatorDeclarationSyntax op => (SyntaxNode?)op.Body ?? op.ExpressionBody?.Expression,
            ConversionOperatorDeclarationSyntax conversion => (SyntaxNode?)conversion.Body ?? conversion.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            LocalFunctionStatementSyntax local => (SyntaxNode?)local.Body ?? local.ExpressionBody?.Expression,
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
                    if (--remaining < 0 || IsUnsafeOrRefSyntax(node) ||
                        node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax or
                        InvocationExpressionSyntax or ObjectCreationExpressionSyntax or
                        ImplicitObjectCreationExpressionSyntax or UsingStatementSyntax or TryStatementSyntax or LockStatementSyntax or
                        AwaitExpressionSyntax or YieldStatementSyntax or ReturnStatementSyntax or GotoStatementSyntax ||
                        node is LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 } ||
                        node is ArgumentSyntax { RefKindKeyword.RawKind: not 0 })
                    { return false; }
                }
            }
        }
        return returned is AnonymousFunctionExpressionSyntax && returned.SyntaxTree == function.SyntaxTree && returned.Span == function.Span;
    }

    internal static bool ReferenceStorageUnreadAfterExposure(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation? compilation,
        Action spend, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (storage.IsDefault)
        { return false; }
        var references = new HashSet<ISymbol>(storage.Where(static symbol => !CSharpOperationSemantics.IsScalar(
            StorageType(symbol))), SymbolEqualityComparer.Default);
        return StorageUnreadAfterExposure(owner, references, storage, compilation, spend, cancellationToken);
    }

    internal static bool StorageUnreadAfterExposure(IMethodSymbol owner, IReadOnlyCollection<ISymbol> watched, ImmutableArray<ISymbol> storage,
        Compilation? compilation, Action? spend, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        watched = RepositoryParameterGuard.NotNull(watched, nameof(watched));
        if (storage.IsDefault || compilation == null || !IsAdmittedOwner(owner) ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            !compilation.ContainsSyntaxTree(owner.DeclaringSyntaxReferences[0].SyntaxTree))
        { return false; }
        var target = watched as HashSet<ISymbol> ?? new HashSet<ISymbol>(watched, SymbolEqualityComparer.Default);
        if (target.Count == 0)
        { return true; }
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword))
        { return false; }
        var body = declaration switch
        {
            BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            LocalFunctionStatementSyntax local => (SyntaxNode?)local.Body ?? local.ExpressionBody?.Expression,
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
                    LockStatementSyntax ||
                IsUnsafeOrRefSyntax(node) ||
                node is UsingStatementSyntax { Declaration: { } usingDeclaration } && DeclaresWatched(usingDeclaration) ||
                node is LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0, Declaration: var localUsing } && DeclaresWatched(localUsing))
            { return false; }
            if (node is not (AnonymousFunctionExpressionSyntax or QueryExpressionSyntax))
            { continue; }
            if (RegionDataFlow.Analyze(model, node) is { Succeeded: true } nodeFlow &&
                !nodeFlow.CapturedInside.Any(allStorage.Contains))
            { continue; }
            SyntaxNode at = node;
            if (node is AnonymousFunctionExpressionSyntax && DelegateLocal(node) is { } holder)
            {
                at = body;
                foreach (var name in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    spend?.Invoke();
                    if (--remaining < 0)
                    { return false; }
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
            if (at.FirstAncestorOrSelf<CatchFilterClauseSyntax>() != null)
            { return false; }
            var start = at == node && node is AnonymousFunctionExpressionSyntax ? DelegateExposure(node) : at.SpanStart;
            if (start < exposure)
            {
                exposure = start;
                exposedBy = node;
                exposedAt = at;
            }
        }
        var exposureLoop = exposedBy == null ? null : OutermostLoop(exposedBy) ?? OutermostLoop(exposedAt!);
        if (model.GetOperation(body, cancellationToken) is not { } root)
        { return false; }
        var priorRead = false;
        var copiedArgument = false;
        foreach (var operation in root.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend?.Invoke();
            if (--remaining < 0)
            { return false; }
            var variable = ReferencedStorage(operation);
            if (variable == null || !target.Contains(variable) || WithinFunction(operation, root))
            { continue; }
            if (operation.Syntax.Span.End > exposure ||
                exposureLoop != null && exposureLoop.Span.Contains(operation.Syntax.Span) ||
                operation.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None })
            { return false; }
            if (exposedBy == exposedAt && exposedBy != null && exposure > exposedBy.SpanStart)
            {
                // A preceding use can be a postcondition that observes the cell at exit.
                // Relax the exposure boundary only when the copies are the sole uses.
                priorRead |= operation.Syntax.Span.End <= exposedBy.SpanStart;
                copiedArgument |= operation.Syntax.Span.End > exposedBy.SpanStart;
            }
        }
        return !priorRead || !copiedArgument;

        int DelegateExposure(SyntaxNode function)
        {
            // A later argument can copy the captured value before the callee gets its delegate.
            // Require direct by-value copies, since conversions or argument handlers can run code.
            if (function.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } list } argument ||
                model.GetOperation(call, cancellationToken) is not IInvocationOperation invocation)
            { return function.SpanStart; }
            var direct = false;
            foreach (var input in invocation.Arguments)
            {
                spend?.Invoke();
                if (--remaining < 0 || input.IsImplicit)
                { return function.SpanStart; }
                if (input.Syntax == argument)
                {
                    direct = input.Value is IDelegateCreationOperation { Target: IAnonymousFunctionOperation } &&
                        input.Parameter?.RefKind == RefKind.None && input.InConversion.IsIdentity;
                }
                else if (input.Syntax.SpanStart > argument.SpanStart &&
                    (input.Value is not (IParameterReferenceOperation or ILocalReferenceOperation) ||
                     input.Parameter?.RefKind != RefKind.None || !input.InConversion.IsIdentity))
                { return function.SpanStart; }
            }
            return direct ? list.Span.End : function.SpanStart;
        }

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

        ILocalSymbol? DelegateLocal(SyntaxNode function)
        {
            if (model.GetOperation(function, cancellationToken)?.Parent is not IDelegateCreationOperation creation ||
                creation.Parent is not IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } ||
                declarator.Syntax.Parent?.Parent is not LocalDeclarationStatementSyntax { UsingKeyword.RawKind: 0 })
            { return null; }
            return declarator.Symbol is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Delegate } holder ? holder : null;
        }
    }

    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return Captures(creation, compilation, cancellationToken, out _, out _, out var unreadWrites, out var referenceWrites) is { } captures &&
            unreadWrites.IsEmpty && referenceWrites.IsEmpty
            ? captures : null;
    }

    internal static bool? Captures(IDelegateCreationOperation creation, Compilation? compilation, CancellationToken cancellationToken,
        out bool newShape, out bool writesCaptures, out ImmutableArray<ISymbol> unreadWrites, out ImmutableArray<ISymbol> referenceWrites)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        newShape = false;
        writesCaptures = false;
        unreadWrites = ImmutableArray<ISymbol>.Empty;
        referenceWrites = ImmutableArray<ISymbol>.Empty;
        return creation.Type is { TypeKind: TypeKind.Delegate } delegateType
            ? Captures(creation.Target, delegateType, compilation, cancellationToken, ref newShape, ref writesCaptures,
                ref unreadWrites, ref referenceWrites)
            : null;
    }

    internal static bool? Captures(IConversionOperation tree, Compilation? compilation, CancellationToken cancellationToken)
    {
        tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
        if (tree.OperatorMethod != null || !SourceBodyGraphs.IsExpressionType(tree.Type))
        { return null; }
        var newShape = false;
        var writesCaptures = false;
        var unreadWrites = ImmutableArray<ISymbol>.Empty;
        var referenceWrites = ImmutableArray<ISymbol>.Empty;
        var captures = Captures(tree.Operand, delegateType: null, compilation, cancellationToken, ref newShape, ref writesCaptures,
            ref unreadWrites, ref referenceWrites);
        return writesCaptures ? null : captures;
    }

    private static bool? Captures(IOperation target, ITypeSymbol? delegateType, Compilation? compilation,
        CancellationToken cancellationToken, ref bool newShape, ref bool writesCaptures, ref ImmutableArray<ISymbol> unreadWrites,
        ref ImmutableArray<ISymbol> referenceWrites, IMethodSymbol? expectedOwner = null, Action? spend = null)
    {
        var localGroup = expectedOwner != null;
        var function = localGroup ? null : target as IAnonymousFunctionOperation;
        var symbol = localGroup
            ? (target as IMethodReferenceOperation)?.Method is { MethodKind: MethodKind.LocalFunction, IsStatic: false } groupMethod
                ? groupMethod.OriginalDefinition : null
            : function?.Symbol ?? (target as IFlowAnonymousFunctionOperation)?.Symbol;
        var owner = symbol?.ContainingSymbol as IMethodSymbol;
        if (symbol == null || compilation == null ||
            localGroup && (owner == null ||
                !SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, expectedOwner!.OriginalDefinition) ||
                !(IsAdmittedOwner(owner) || owner.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction)))
        { return null; }
        SyntaxNode? expression = localGroup
            ? symbol.DeclaringSyntaxReferences is { Length: 1 } refs
                ? refs[0].GetSyntax(cancellationToken) as LocalFunctionStatementSyntax : null
            : target.Syntax is AnonymousFunctionExpressionSyntax lambda ? lambda : OutermostQuery(target.Syntax);
        if (expression == null || !compilation.ContainsSyntaxTree(expression.SyntaxTree))
        { return null; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        var isQuery = expression is QueryExpressionSyntax;
        var nestedQuote = !localGroup && delegateType == null && owner is { MethodKind: MethodKind.AnonymousFunction, DeclaringSyntaxReferences.Length: 1 } &&
            owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is AnonymousFunctionExpressionSyntax enclosing &&
            enclosing.SyntaxTree == expression.SyntaxTree && QuotedLambdaBody.Conversion(model, enclosing, cancellationToken) != null;
        if (owner is { DeclaringSyntaxReferences.Length: not 1 } ||
            !localGroup && !nestedQuote && owner is { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, ContainingSymbol: not IMethodSymbol } ||
            owner == null && symbol.ContainingSymbol is not (IFieldSymbol or IPropertySymbol or IEventSymbol))
        { return null; }
        var requireNoClosure = localGroup && !IsAdmittedOwner(owner!);
        var remaining = MaximumWork;
        var usesThis = false;
        IOperation? rootOperation = localGroup ? model.GetOperation(expression, cancellationToken) : function;
        if (rootOperation == null)
        {
            if (localGroup || model.GetOperation(expression, cancellationToken) is not { } root)
            { return null; }
            foreach (var operation in root.DescendantsAndSelf())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return null; }
                if (operation is IAnonymousFunctionOperation anonymous && SymbolEqualityComparer.Default.Equals(anonymous.Symbol, symbol))
                { rootOperation = anonymous; break; }
            }
            if (rootOperation == null)
            { return null; }
        }
        HashSet<ISymbol>? queryReferenced = null;
        var captured = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        (IMethodSymbol Owner, HashSet<ISymbol> Cells)? frame =
            delegateType != null && !isQuery && owner != null && !requireNoClosure ? (owner, captured) : null;
        var counters = frame != null && !localGroup && owner?.IsAsync == true && !symbol.IsAsync
            ? new HashSet<ISymbol>(SymbolEqualityComparer.Default) : null;
        foreach (var operation in rootOperation.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend?.Invoke();
            var local = LocalFunctionCallee(operation);
            var directFrame = WithinFunction(operation, rootOperation) ? null : frame;
            if (--remaining < 0 ||
                operation is ILocalFunctionOperation { Symbol: { IsStatic: false } localFunction } && !DeclaredWithin(localFunction, symbol) ||
                local != null && !SymbolEqualityComparer.Default.Equals(local.OriginalDefinition, symbol.OriginalDefinition) &&
                    !DeclaredWithin(local.OriginalDefinition, symbol.OriginalDefinition) &&
                    !CollectLocalFunctionCaptures(local, compilation, ref remaining, cancellationToken,
                        directFrame, operation is IInvocationOperation ? counters : null,
                        onThis: directFrame == null ? null : () => usesThis = true))
            { return null; }
            newShape |= local != null || operation is ILocalFunctionOperation;
            if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            { usesThis = true; }
            if (isQuery && !IsInsideNameOf(operation, rootOperation) &&
                ReferencedStorage(operation) is { } referenced && referenced is not ILocalSymbol { IsConst: true })
            { (queryReferenced ??= new(SymbolEqualityComparer.Default)).Add(referenced); }
        }
        if (RegionDataFlow.Analyze(model, expression) is not { Succeeded: true } flow)
        { return null; }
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
            if (owner == null)
            { return null; }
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
            if (capture is not (ILocalSymbol or IParameterSymbol))
            { return null; }
            if (!SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol?.OriginalDefinition, owner.OriginalDefinition) &&
                (!nestedQuote || capture.ContainingSymbol is not IMethodSymbol enclosingOwner ||
                    !SourceBodyGraphs.StableCapture(capture, enclosingOwner, model, cancellationToken)))
            { return null; }
            captured.Add(capture);
        }
        // A clause with no external storage or receiver needs no owner frame.
        if (!usesThis && captured.Count == 0)
        { return false; }
        if (owner == null || requireNoClosure || usesThis && owner.MethodKind == MethodKind.Constructor ||
            !nestedQuote && !IsAdmittedOwner(owner) && (usesThis || owner.ContainingSymbol is not IMethodSymbol))
        { return null; }
        if (captured.Count != 0)
        {
            var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
            var body = declaration.SyntaxTree == expression.SyntaxTree ? model.GetOperation(declaration, cancellationToken) : null;
            var writes = false;
            HashSet<ISymbol>? unread = null;
            HashSet<ISymbol>? directReferences = null;
            HashSet<int>? groups = null;
            if (body == null || body.Descendants().Any(operation =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                spend?.Invoke();
                var variable = ReferencedStorage(operation);
                if (--remaining < 0)
                { return true; }
                if (variable == null || !captured.Contains(variable) || !WithinFunction(operation, body) || !MayChange(operation, 0))
                { return false; }
                writes = true;
                if (!WithinAnonymousFunction(operation, body))
                {
                    groups ??= LocalFunctionGroupSpans(body.Descendants(), owner, cancellationToken);
                    if (!IsCallbackUse(operation, body, groups))
                    { return counters?.Contains(variable) != true || !IsAtomicCounterUpdate(operation, compilation); }
                }
                switch (ClassifyLambdaCaptureWrite(operation, variable, body, compilation, captured, groups))
                {
                    case LambdaCaptureWriteVerdict.Scalar:
                        break;
                    case LambdaCaptureWriteVerdict.Forgettable:
                        (directReferences ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(variable);
                        break;
                    default:
                        (unread ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(variable);
                        break;
                }
                return false;
            }))
            { return null; }
            writesCaptures = writes;
            if (unread != null)
            {
                newShape = true;
                unreadWrites = unread.ToImmutableArray();
            }
            if (directReferences != null)
            {
                newShape = true;
                referenceWrites = directReferences.ToImmutableArray();
            }
        }
        return usesThis || captured.Count != 0;
    }

    private static bool IsPrimaryConstructorCapture(IParameterSymbol parameter, IMethodSymbol owner, IMethodSymbol function,
        CancellationToken cancellationToken)
    {
        if (owner.IsStatic || function.IsStatic || owner.ContainingType.TypeKind != TypeKind.Class ||
            parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ||
            !SymbolEqualityComparer.Default.Equals(constructor.ContainingType.OriginalDefinition, owner.ContainingType.OriginalDefinition) ||
            constructor.DeclaringSyntaxReferences.Length != 1)
        { return false; }
        return constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is TypeDeclarationSyntax { ParameterList: not null };
    }

    // Without an owner frame, the caller requires independence from all enclosing storage.
    internal static bool CollectLocalFunctionCaptures(IMethodSymbol function, Compilation compilation, ref int remaining,
        CancellationToken cancellationToken, (IMethodSymbol Owner, HashSet<ISymbol> Cells)? frame = null,
        HashSet<ISymbol>? counters = null, HashSet<IMethodSymbol>? visited = null, Action? onThis = null)
    {
        function = function.OriginalDefinition;
        if (function.MethodKind != MethodKind.LocalFunction)
        { return false; }
        if (function.IsStatic)
        { return true; }
        visited ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        if (!visited.Add(function))
        { return true; }
        if (function.DeclaringSyntaxReferences.Length != 1 ||
            function.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax syntax ||
            !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, cancellationToken) is not { } body)
        { return false; }
        // Only a direct continuation helper can update an async frame's counter.
        var atomic = counters != null && frame is { } target && target.Owner is { MethodKind: MethodKind.Ordinary, IsAsync: true } &&
            function is { IsAsync: false, ReturnsVoid: true, Parameters.IsEmpty: true } &&
            SymbolEqualityComparer.Default.Equals(function.ContainingSymbol, target.Owner);
        var updatesCounter = false;
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var callee = LocalFunctionCallee(operation);
            if (--remaining < 0)
            { return false; }
            if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                if (onThis == null || WithinFunction(operation, body) && !IsInsideNameOf(operation, body))
                { return false; }
                onThis();
            }
            if (callee != null || operation is IAnonymousFunctionOperation or ILocalFunctionOperation or IInstanceReferenceOperation)
            { atomic = false; }
            // A check performed with the owner frame cannot establish independence for a nested callback.
            var nested = callee != null && frame != null && WithinFunction(operation, body);
            if (callee != null && !DeclaredWithin(callee.OriginalDefinition, function) &&
                !CollectLocalFunctionCaptures(callee, compilation, ref remaining, cancellationToken,
                    nested ? null : frame, visited: nested ? null : visited, onThis: nested ? null : onThis))
            { return false; }
            if (frame == null || ReferencedStorage(operation) is not { } variable || DeclaredWithin(variable, function))
            { continue; }
            if (WithinFunction(operation, body) && !IsInsideNameOf(operation, body))
            { return false; }
            if (!MayChange(operation, 0))
            { continue; }
            if (!atomic || !IsAtomicCounterUpdate(operation, compilation))
            { return false; }
            counters!.Add(variable);
            updatesCounter = true;
        }
        if (updatesCounter && !atomic || RegionDataFlow.Analyze(model, syntax) is not { Succeeded: true } flow)
        { return false; }
        foreach (var capture in flow.CapturedInside)
        {
            if (DeclaredWithin(capture, function))
            { continue; }
            if (capture is IParameterSymbol { IsThis: true })
            {
                if (onThis == null)
                { return false; }
                onThis();
                continue;
            }
            if (frame is not { } current || !IsOwnerStorageCapture(capture, current.Owner) ||
                !updatesCounter && !SourceBodyGraphs.StableCapture(capture, current.Owner, model, cancellationToken))
            { return false; }
            current.Cells.Add(capture);
        }
        return true;
    }

    internal static IOperation? FrameCapture(IOperation body, IMethodSymbol owner, Func<IOperation, bool>? elided, CancellationToken cancellationToken,
        Action? spend = null, bool includeAnonymous = true)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        var model = body.SemanticModel!;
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
                if (!localFlow.Succeeded || localFlow.CapturedInside.Any(capture => IsOwnerStorageCapture(capture, owner)) &&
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
            if (IsElided(expression))
            { continue; }
            if (RegionDataFlow.Analyze(model, expression) is not { Succeeded: true } flow ||
                flow.CapturedInside.Any(capture => IsOwnerStorageCapture(capture, owner)))
            { return function ?? body; }
        }
        return null;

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

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxNode, FunctionKinds> s_functionKinds = new();

    private static readonly FunctionKinds s_noFunctions = new();

    private sealed class FunctionKinds
    {
        internal ImmutableArray<SyntaxNode> Functions = ImmutableArray<SyntaxNode>.Empty;

        internal bool CapturesFrame;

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
            MethodKind.EventAdd or MethodKind.EventRemove or
            MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation;
    }

    private static bool DeclaredWithin(ISymbol capture, IMethodSymbol function)
    {
        for (var container = capture.ContainingSymbol; container is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } nested;
            container = nested.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(nested.OriginalDefinition, function.OriginalDefinition))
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

    private static HashSet<int> LocalFunctionGroupSpans(IEnumerable<IOperation> operations, IMethodSymbol owner, CancellationToken cancellationToken)
    {
        var groups = new HashSet<int>();
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is IMethodReferenceOperation { Parent: IDelegateCreationOperation,
                    Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } method } &&
                SymbolEqualityComparer.Default.Equals(method.ContainingSymbol?.OriginalDefinition, owner.OriginalDefinition) &&
                method.DeclaringSyntaxReferences.Length == 1)
            { groups.Add(method.DeclaringSyntaxReferences[0].Span.Start); }
        }
        return groups;
    }

    private static IMethodSymbol? LocalFunctionCallee(IOperation operation) => operation switch
    {
        IInvocationOperation { TargetMethod: { MethodKind: MethodKind.LocalFunction } callee } => callee,
        IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction } referenced } => referenced,
        _ => null
    };

    private static ISymbol? ReferencedStorage(IOperation operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        _ => null
    };

    private static bool IsOwnerStorageCapture(ISymbol capture, IMethodSymbol owner)
    {
        return capture is ILocalSymbol or IParameterSymbol { IsThis: false } &&
            SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, owner.OriginalDefinition);
    }

    internal static HashSet<ISymbol>? NestedWrites(IOperation body, Func<bool> spend, CancellationToken cancellationToken)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        var written = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!spend())
            { return null; }
            if (ReferencedStorage(operation) is { } variable && WithinFunction(operation, body) && MayChange(operation, 0))
            { written.Add(variable); }
        }
        return written;
    }

    internal static bool MayChange(IOperation use, int depth)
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
        if (parent is IDynamicInvocationOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation)
        { return true; }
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
