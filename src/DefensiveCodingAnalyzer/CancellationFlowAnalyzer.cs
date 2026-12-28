using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.DefensiveCodingAnalyzer;

// Repository-only rule: asynchronous APIs accept a token and pass it to
// cancellable asynchronous operations whenever the callee offers one.
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CancellationFlowAnalyzer : DiagnosticAnalyzer
{
    public const string MissingTokenId = "SPINT002";
    public const string DroppedTokenId = "SPINT003";
    public const string OptionalTokenId = "SPINT004";
    public const string NoTokenId = "SPINT005";

    private static readonly DiagnosticDescriptor MissingToken = new(
        MissingTokenId,
        "Accept a cancellation token in asynchronous methods",
        "Asynchronous method '{0}' must accept a CancellationToken",
        "Cancellation",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Repository asynchronous methods must expose cancellation to their callers.");

    private static readonly DiagnosticDescriptor DroppedToken = new(
        DroppedTokenId,
        "Forward the available cancellation token",
        "Pass the available CancellationToken to '{0}'",
        "Cancellation",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "An asynchronous method with a token must use a cancellable overload when one is available.");

    private static readonly DiagnosticDescriptor OptionalToken = new(
        OptionalTokenId,
        "Require explicit cancellation tokens",
        "CancellationToken parameter '{0}' must not be optional",
        "Cancellation",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Repository methods must require callers to supply a cancellation token explicitly.");

    private static readonly DiagnosticDescriptor NoToken = new(
        NoTokenId,
        "Use a cancellable token",
        "CancellationToken.None prevents the operation from being canceled",
        "Cancellation",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Repository code, including tests, must pass a cancellable token.");
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [MissingToken, DroppedToken, OptionalToken, NoToken];

    private sealed class WellKnownTypes(Compilation compilation)
    {
        internal readonly INamedTypeSymbol? CancellationToken =
            compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
        internal readonly INamedTypeSymbol? CancellationTokenSource =
            compilation.GetTypeByMetadataName("System.Threading.CancellationTokenSource");
        internal readonly INamedTypeSymbol? Task =
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        internal readonly INamedTypeSymbol? TaskOfT =
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
        internal readonly INamedTypeSymbol? ValueTask =
            compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
        internal readonly INamedTypeSymbol? ValueTaskOfT =
            compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        internal readonly INamedTypeSymbol? AsyncEnumerableOfT =
            compilation.GetTypeByMetadataName("System.Collections.Generic.IAsyncEnumerable`1");
        internal readonly INamedTypeSymbol? ConfiguredCancelableAsyncEnumerableOfT =
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredCancelableAsyncEnumerable`1");
        internal readonly INamedTypeSymbol? TaskAsyncEnumerableExtensions =
            compilation.GetTypeByMetadataName("System.Threading.Tasks.TaskAsyncEnumerableExtensions");
    }

    public override void Initialize(AnalysisContext context)
    {
        context = RepositoryParameterGuard.NotNull(context, nameof(context));
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var symbols = new WellKnownTypes(compilationContext.Compilation);
            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeParameter(nodeContext, symbols.CancellationToken),
                SyntaxKind.Parameter);
            compilationContext.RegisterOperationAction(
                operationContext => AnalyzeNoToken(operationContext, symbols.CancellationToken),
                OperationKind.PropertyReference);
            // Test runner signatures are framework-owned; test helpers are not
            // production cancellation boundaries.
            if (TestProjects.Contains(compilationContext.Options))
            {
                return;
            }

            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeMethod(nodeContext, symbols),
                SyntaxKind.MethodDeclaration);
            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeLocalFunction(nodeContext, symbols),
                SyntaxKind.LocalFunctionStatement);
            compilationContext.RegisterOperationAction(
                operationContext => AnalyzeAnonymousFunction(operationContext, symbols),
                OperationKind.AnonymousFunction);
        });
    }

    private static void AnalyzeNoToken(OperationAnalysisContext context, INamedTypeSymbol? tokenType)
    {
        if (context.Operation is not IPropertyReferenceOperation { Property: var property } reference ||
            !property.IsStatic || property.Name != "None" ||
            !SymbolEqualityComparer.Default.Equals(property.ContainingType, tokenType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(NoToken, reference.Syntax.GetLocation()));
    }

    private static void AnalyzeParameter(SyntaxNodeAnalysisContext context, INamedTypeSymbol? tokenType)
    {
        if (context.Node is not ParameterSyntax { Default: not null } parameter ||
            context.SemanticModel.GetDeclaredSymbol(parameter, context.CancellationToken) is not IParameterSymbol symbol ||
            !SymbolEqualityComparer.Default.Equals(symbol.Type, tokenType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(OptionalToken,
            parameter.Identifier.GetLocation(), parameter.Identifier.ValueText));
    }

    private static bool MayBeAsyncDeclaration(SyntaxTokenList modifiers, string name)
    {
        return modifiers.Any(static modifier => modifier.IsKind(SyntaxKind.AsyncKeyword)) ||
            name.EndsWith("Async", StringComparison.Ordinal);
    }

    private static void AnalyzeMethod(SyntaxNodeAnalysisContext context, WellKnownTypes symbols)
    {
        if (context.Node is not MethodDeclarationSyntax method ||
            method.Body == null && method.ExpressionBody == null ||
            !MayBeAsyncDeclaration(method.Modifiers, method.Identifier.ValueText) ||
            context.SemanticModel.GetDeclaredSymbol(method, context.CancellationToken) is not IMethodSymbol symbol)
        {
            return;
        }

        AnalyzeCallable(context.SemanticModel, context.Compilation, context.ReportDiagnostic,
            symbols, symbol, method.Modifiers,
            (SyntaxNode?)method.Body ?? method.ExpressionBody!, method.Identifier.GetLocation(),
            method, isLocalFunction: false, isAnonymous: false, context.CancellationToken);
    }

    private static void AnalyzeLocalFunction(SyntaxNodeAnalysisContext context, WellKnownTypes symbols)
    {
        if (context.Node is not LocalFunctionStatementSyntax local ||
            local.Body == null && local.ExpressionBody == null ||
            !MayBeAsyncDeclaration(local.Modifiers, local.Identifier.ValueText) ||
            context.SemanticModel.GetDeclaredSymbol(local, context.CancellationToken) is not IMethodSymbol symbol)
        {
            return;
        }

        AnalyzeCallable(context.SemanticModel, context.Compilation, context.ReportDiagnostic,
            symbols, symbol, local.Modifiers,
            (SyntaxNode?)local.Body ?? local.ExpressionBody!, local.Identifier.GetLocation(),
            local, isLocalFunction: true, isAnonymous: false, context.CancellationToken);
    }

    private static void AnalyzeAnonymousFunction(OperationAnalysisContext context, WellKnownTypes symbols)
    {
        var operation = (IAnonymousFunctionOperation)context.Operation;
        if (operation.Syntax is not AnonymousFunctionExpressionSyntax syntax)
        {
            return;
        }

        AnalyzeCallable(operation.SemanticModel!, context.Compilation, context.ReportDiagnostic,
            symbols, operation.Symbol, default, syntax.Body,
            syntax.GetLocation(), syntax, isLocalFunction: false, isAnonymous: true, context.CancellationToken);
    }

    private static void AnalyzeCallable(SemanticModel semanticModel, Compilation compilation,
        Action<Diagnostic> reportDiagnostic,
        WellKnownTypes symbols, IMethodSymbol symbol,
        SyntaxTokenList modifiers, SyntaxNode body, Location identifierLocation,
        SyntaxNode declaration, bool isLocalFunction, bool isAnonymous, CancellationToken cancellationToken)
    {
        var tokenType = symbols.CancellationToken;
        if (tokenType == null || !IsAsyncApi(symbol, modifiers, symbols, isAnonymous))
        {
            return;
        }

        var tokenBuilder = ImmutableArray.CreateBuilder<IParameterSymbol>();
        tokenBuilder.AddRange(symbol.Parameters.Where(parameter =>
            SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)));
        if ((isLocalFunction || isAnonymous) && !symbol.IsStatic)
        {
            foreach (var ancestor in declaration.Ancestors())
            {
                var enclosing = GetCallableSymbol(ancestor, semanticModel, cancellationToken);
                if (enclosing == null)
                {
                    continue;
                }
                tokenBuilder.AddRange(enclosing.Parameters.Where(parameter =>
                    SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)));
                if (ancestor is BaseMethodDeclarationSyntax || enclosing.IsStatic)
                {
                    break;
                }
            }
        }

        var tokens = tokenBuilder.ToImmutable();
        if (tokens.IsEmpty)
        {
            // Delegate signatures are owned by the caller; only forwarding is
            // checked inside anonymous functions with available tokens.
            if (!isAnonymous && (isLocalFunction || !IsFixedSignature(symbol, compilation, cancellationToken)))
            {
                reportDiagnostic(Diagnostic.Create(MissingToken,
                    identifierLocation, symbol.Name));
            }
            return;
        }

        foreach (var node in body.DescendantNodesAndSelf(DescendIntoCurrentMethod))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is InvocationExpressionSyntax invocation &&
                semanticModel.GetOperation(invocation, cancellationToken) is IInvocationOperation operation &&
                HasDroppedToken(operation, symbols, tokenType, tokens, semanticModel, cancellationToken))
            {
                reportDiagnostic(Diagnostic.Create(DroppedToken,
                    invocation.GetLocation(), operation.TargetMethod.Name));
            }
            else if (node is CommonForEachStatementSyntax loop && !loop.AwaitKeyword.IsKind(SyntaxKind.None) &&
                RequiresEnumerationToken(loop, symbols, tokenType, tokens, semanticModel, cancellationToken))
            {
                reportDiagnostic(Diagnostic.Create(DroppedToken,
                    loop.Expression.GetLocation(), "GetAsyncEnumerator"));
            }
        }
    }

    private static IMethodSymbol? GetCallableSymbol(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        return node switch
        {
            BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax =>
                model.GetDeclaredSymbol(node, cancellationToken) as IMethodSymbol,
            AnonymousFunctionExpressionSyntax =>
                (model.GetOperation(node, cancellationToken) as IAnonymousFunctionOperation)?.Symbol,
            _ => null
        };
    }

    private static bool IsAsyncApi(IMethodSymbol symbol, SyntaxTokenList modifiers,
        WellKnownTypes symbols, bool isAnonymous)
    {
        if (symbol.IsAsync || modifiers.Any(static modifier => modifier.IsKind(SyntaxKind.AsyncKeyword)))
        {
            return true;
        }
        return (isAnonymous || symbol.Name.EndsWith("Async", StringComparison.Ordinal)) &&
            IsTaskLike(symbol.ReturnType, symbols);
    }

    private static bool IsTaskLike(ITypeSymbol type, WellKnownTypes symbols)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }
        var definition = named.OriginalDefinition;
        return SymbolEqualityComparer.Default.Equals(definition, symbols.Task) ||
            SymbolEqualityComparer.Default.Equals(definition, symbols.TaskOfT) ||
            SymbolEqualityComparer.Default.Equals(definition, symbols.ValueTask) ||
            SymbolEqualityComparer.Default.Equals(definition, symbols.ValueTaskOfT) ||
            SymbolEqualityComparer.Default.Equals(definition, symbols.AsyncEnumerableOfT);
    }

    private static bool IsFixedSignature(IMethodSymbol method, Compilation compilation,
        CancellationToken cancellationToken)
    {
        return method.IsOverride || method.ExplicitInterfaceImplementations.Length != 0 ||
            SymbolEqualityComparer.Default.Equals(method, compilation.GetEntryPoint(cancellationToken)) ||
            method.ContainingType.AllInterfaces.SelectMany(static contract => contract.GetMembers())
                .OfType<IMethodSymbol>().Any(member => SymbolEqualityComparer.Default.Equals(
                    method.ContainingType.FindImplementationForInterfaceMember(member), method));
    }

    private static bool DescendIntoCurrentMethod(SyntaxNode node)
    {
        return node is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax;
    }

    private static bool HasDroppedToken(IInvocationOperation invocation, WellKnownTypes symbols, ITypeSymbol tokenType,
        ImmutableArray<IParameterSymbol> availableTokens, SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var target = invocation.TargetMethod;
        if (target.Parameters.Any(parameter =>
                SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)))
        {
            return !invocation.Arguments.Any(argument =>
                argument.Parameter is { } parameter &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType) &&
                argument.ArgumentKind != ArgumentKind.DefaultValue &&
                FlowsFromAvailableToken(argument.Value, symbols, availableTokens, semanticModel,
                    ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default), 0, cancellationToken));
        }

        // A query expression calls its operators without invocation syntax, so there
        // is no argument list to extend and no token name is offered for one.
        var syntax = invocation.Syntax as InvocationExpressionSyntax;

        // Ask the compiler to bind the actual call with an added named token.
        // This preserves inference, ref kinds, accessibility and receiver rules.
        var tokenNames = (syntax is null ? [] : semanticModel.GetMemberGroup(syntax.Expression, cancellationToken))
            .OfType<IMethodSymbol>().SelectMany(static method => method.Parameters)
            .Where(parameter => SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType))
            .Select(static parameter => parameter.Name).Distinct(StringComparer.Ordinal);
        foreach (var name in tokenNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tokenName = SyntaxFactory.QualifiedName(
                SyntaxFactory.QualifiedName(
                    SyntaxFactory.AliasQualifiedName(SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)),
                        SyntaxFactory.IdentifierName("System")),
                    SyntaxFactory.IdentifierName("Threading")),
                SyntaxFactory.IdentifierName("CancellationToken"));
            var parameterName = SyntaxFactory.IdentifierName(
                SyntaxFactory.Identifier(default, SyntaxKind.IdentifierToken, "@" + name, name, default));
            var argument = SyntaxFactory.Argument(SyntaxFactory.DefaultExpression(tokenName))
                .WithNameColon(SyntaxFactory.NameColon(parameterName));
            var replacement = syntax!.WithArgumentList(syntax.ArgumentList.AddArguments(argument));
            var binding = semanticModel.GetSpeculativeSymbolInfo(syntax.SpanStart, replacement, SpeculativeBindingOption.BindAsExpression);
            if (binding.Symbol is IMethodSymbol bound &&
                semanticModel.IsAccessible(syntax.SpanStart, bound) &&
                bound.Parameters.Any(parameter => parameter.Name == name &&
                    SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool RequiresEnumerationToken(CommonForEachStatementSyntax loop, WellKnownTypes symbols, ITypeSymbol tokenType,
        ImmutableArray<IParameterSymbol> availableTokens, SemanticModel model, CancellationToken cancellationToken)
    {
        var enumerator = model.GetForEachStatementInfo(loop).GetEnumeratorMethod;
        if (enumerator == null)
        {
            return false;
        }
        var collection = model.GetOperation(loop.Expression, cancellationToken);
        if (!enumerator.Parameters.Any(parameter => SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)) &&
            !SymbolEqualityComparer.Default.Equals(collection?.Type?.OriginalDefinition, symbols.ConfiguredCancelableAsyncEnumerableOfT))
        {
            return false;
        }
        return !HasEnumerationCancellation(collection, symbols, tokenType, availableTokens, model,
            ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default), 0, cancellationToken);
    }

    private static bool HasEnumerationCancellation(IOperation? collection, WellKnownTypes symbols, ITypeSymbol tokenType,
        ImmutableArray<IParameterSymbol> availableTokens, SemanticModel model,
        ImmutableHashSet<ISymbol>.Builder visited, int depth, CancellationToken cancellationToken)
    {
        if (collection == null || depth >= 16)
        {
            return false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (collection is IConversionOperation conversion)
        {
            return HasEnumerationCancellation(conversion.Operand, symbols, tokenType, availableTokens, model, visited, depth + 1, cancellationToken);
        }
        if (collection is ILocalReferenceOperation local && visited.Add(local.Local) &&
            !IsReassigned(local.Local, local.Syntax, model, cancellationToken) &&
            local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is
                VariableDeclaratorSyntax { Initializer.Value: { } initializer })
        {
            return HasEnumerationCancellation(model.GetOperation(initializer, cancellationToken), symbols, tokenType,
                availableTokens, model, visited, depth + 1, cancellationToken);
        }
        if (collection is not IInvocationOperation invocation)
        {
            return false;
        }

        var owner = invocation.TargetMethod.ContainingType.OriginalDefinition;
        var isEnumerableWrapper = SymbolEqualityComparer.Default.Equals(owner, symbols.TaskAsyncEnumerableExtensions) ||
            SymbolEqualityComparer.Default.Equals(owner, symbols.ConfiguredCancelableAsyncEnumerableOfT);
        if (isEnumerableWrapper && invocation.TargetMethod.Name == "ConfigureAwait")
        {
            return HasEnumerationCancellation(invocation.Instance ?? invocation.Arguments.FirstOrDefault()?.Value,
                symbols, tokenType, availableTokens, model, visited, depth + 1, cancellationToken);
        }

        // Explicit token-bearing producer/WithCancellation calls are already
        // checked by HasDroppedToken. Do not duplicate their diagnostics here.
        return invocation.TargetMethod.Parameters.Any(parameter =>
                SymbolEqualityComparer.Default.Equals(parameter.Type, tokenType)) ||
            HasDroppedToken(invocation, symbols, tokenType, availableTokens, model, cancellationToken);
    }

    private static bool FlowsFromAvailableToken(IOperation value, WellKnownTypes symbols,
        ImmutableArray<IParameterSymbol> availableTokens, SemanticModel semanticModel,
        ImmutableHashSet<ISymbol>.Builder visited, int depth, CancellationToken cancellationToken,
        SyntaxNode? arrayObservation = null)
    {
        if (depth >= 16)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        switch (value)
        {
            case IConversionOperation conversion:
                return FlowsFromAvailableToken(conversion.Operand, symbols, availableTokens,
                    semanticModel, visited, depth + 1, cancellationToken, arrayObservation);
            case IParameterReferenceOperation parameter:
                return availableTokens.Any(candidate =>
                    SymbolEqualityComparer.Default.Equals(candidate, parameter.Parameter)) &&
                    !IsReassigned(parameter.Parameter, parameter.Syntax, semanticModel, cancellationToken);
            case ILocalReferenceOperation local:
                if (!visited.Add(local.Local))
                {
                    return false;
                }
                try
                {
                    if (IsReassigned(local.Local, local.Syntax, semanticModel, cancellationToken) ||
                        local.Local.Type is IArrayTypeSymbol && HasArrayMutationOrEscape(local.Local, arrayObservation ?? local.Syntax,
                            symbols, semanticModel, ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default), cancellationToken) ||
                        local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                            is not VariableDeclaratorSyntax { Initializer: { Value: var initializer } })
                    {
                        return false;
                    }
                    var initialValue = semanticModel.GetOperation(initializer, cancellationToken);
                    return initialValue != null && FlowsFromAvailableToken(initialValue, symbols, availableTokens,
                        semanticModel, visited, depth + 1, cancellationToken,
                        local.Local.Type is IArrayTypeSymbol ? arrayObservation ?? local.Syntax : null);
                }
                finally
                {
                    visited.Remove(local.Local);
                }
            case IPropertyReferenceOperation property when
                property.Property.Name == "Token" &&
                SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, symbols.CancellationTokenSource) &&
                property.Instance != null:
                return FlowsFromAvailableToken(property.Instance, symbols, availableTokens,
                    semanticModel, visited, depth + 1, cancellationToken);
            case IInvocationOperation invocation when IsLinkedTokenSource(invocation.TargetMethod, symbols):
                return invocation.Arguments.Any(argument =>
                    FlowsFromAvailableToken(argument.Value, symbols, availableTokens,
                        semanticModel, visited, depth + 1, cancellationToken));
            case IArrayCreationOperation array when array.Initializer != null:
                return array.Initializer.ElementValues.Any(element =>
                    FlowsFromAvailableToken(element, symbols, availableTokens,
                        semanticModel, visited, depth + 1, cancellationToken));
            case IConditionalOperation conditional:
                return conditional.WhenFalse is { } whenFalse &&
                    FlowsFromAvailableToken(conditional.WhenTrue, symbols, availableTokens,
                        semanticModel, visited, depth + 1, cancellationToken, arrayObservation) &&
                    FlowsFromAvailableToken(whenFalse, symbols, availableTokens,
                        semanticModel, visited, depth + 1, cancellationToken, arrayObservation);
            default:
                return false;
        }
    }

    private static bool IsLinkedTokenSource(IMethodSymbol method, WellKnownTypes symbols)
    {
        return method.IsStatic && method.Name == "CreateLinkedTokenSource" &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.CancellationTokenSource);
    }

    private static SyntaxNode? GetCallableScope(SyntaxNode node)
    {
        return node.Ancestors().FirstOrDefault(static ancestor =>
            ancestor is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
    }

    private static bool MayRunBefore(SyntaxNode mutation, SyntaxNode use, SyntaxNode scope)
    {
        if (mutation.SpanStart < use.SpanStart ||
            !ReferenceEquals(GetCallableScope(use), scope) ||
            !ReferenceEquals(GetCallableScope(mutation), scope))
        {
            return true;
        }
        // A later write in the same loop can precede the next iteration's read.
        return use.Ancestors().TakeWhile(ancestor => !ReferenceEquals(ancestor, scope)).Any(ancestor =>
            ancestor is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax &&
            ancestor.Span.Contains(mutation.Span));
    }

    private static bool RefersToSymbol(ExpressionSyntax expression, ISymbol symbol, SemanticModel model, CancellationToken cancellationToken)
    {
        // Roslyn binds the write target inside the parentheses. The wrapper
        // itself can have no operation even when the assignment is valid.
        while (expression is ParenthesizedExpressionSyntax parentheses)
        {
            expression = parentheses.Expression;
        }
        return TargetsSymbol(model.GetOperation(expression, cancellationToken), symbol);
    }

    private static bool TargetsSymbol(IOperation? target, ISymbol symbol)
    {
        return target switch
        {
            ILocalReferenceOperation local => SymbolEqualityComparer.Default.Equals(local.Local, symbol),
            IParameterReferenceOperation parameter => SymbolEqualityComparer.Default.Equals(parameter.Parameter, symbol),
            ITupleOperation tuple => tuple.Elements.Any(element => TargetsSymbol(element, symbol)),
            IDeclarationExpressionOperation declaration => TargetsSymbol(declaration.Expression, symbol),
            // Element stores invalidate array contents, but evaluating an index
            // or a property receiver does not write the symbols read there.
            IArrayElementReferenceOperation element => TargetsSymbol(element.ArrayReference, symbol),
            _ => false
        };
    }

    private static bool IsReassigned(ISymbol symbol, SyntaxNode use, SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var declaration = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
        var scope = declaration == null ? null : GetCallableScope(declaration);
        if (scope == null)
        {
            return true;
        }

        foreach (var node in scope.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is not AssignmentExpressionSyntax and not RefExpressionSyntax &&
                !(node is ArgumentSyntax candidateArgument &&
                    candidateArgument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword))
            {
                continue;
            }
            if (!MayRunBefore(node, use, scope))
            {
                continue;
            }
            if (node is AssignmentExpressionSyntax assignment &&
                RefersToSymbol(assignment.Left, symbol, semanticModel, cancellationToken) ||
                node is ArgumentSyntax argument && argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword &&
                RefersToSymbol(argument.Expression, symbol, semanticModel, cancellationToken) ||
                node is RefExpressionSyntax reference &&
                RefersToSymbol(reference.Expression, symbol, semanticModel, cancellationToken))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasArrayMutationOrEscape(ILocalSymbol array, SyntaxNode use, WellKnownTypes symbols, SemanticModel model,
        ImmutableHashSet<ISymbol>.Builder visited, CancellationToken cancellationToken)
    {
        if (!visited.Add(array))
        {
            return false;
        }
        // Callers ask only after IsReassigned found the array's callable scope.
        var scope = GetCallableScope(array.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken))!;
        foreach (var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, array) ||
                !MayRunBefore(identifier, use, scope))
            {
                continue;
            }
            SyntaxNode value = identifier;
            while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
            {
                value = value.Parent;
            }
            if (value.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax aliasDeclaration } &&
                model.GetDeclaredSymbol(aliasDeclaration, cancellationToken) is ILocalSymbol alias &&
                alias.Type is IArrayTypeSymbol)
            {
                if (IsReassigned(alias, use, model, cancellationToken) ||
                    HasArrayMutationOrEscape(alias, use, symbols, model, visited, cancellationToken))
                {
                    return true;
                }
                continue;
            }
            if (value.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Length" or "LongLength" })
            {
                continue;
            }
            if (value.Parent is ElementAccessExpressionSyntax element &&
                element.Parent is not AssignmentExpressionSyntax and not RefExpressionSyntax)
            {
                continue;
            }
            if (value.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } &&
                model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol method &&
                IsLinkedTokenSource(method, symbols))
            {
                continue;
            }
            return true;
        }
        return false;
    }
}
