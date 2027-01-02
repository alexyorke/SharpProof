using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    internal static bool TryGetTaskLikeBuilder(IMethodSymbol method, out INamedTypeSymbol? builder)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        builder = null;
        if (!method.IsAsync || method.ReturnType is not INamedTypeSymbol { Arity: <= 1 } task)
        { return false; }

        // An override replaces the type attribute, even when the override itself is invalid.
        var attributes = HasMethodBuilder(method) ? method.GetAttributes() : task.GetAttributes();
        var selected = attributes.Where(IsMethodBuilderAttribute).Take(2).ToArray();
        if (selected.Length != 1)
        { return false; }
        if (selected[0] is not { AttributeClass: { ContainingAssembly: { } core } attributeClass, ConstructorArguments.Length: 1 } ||
            !IsCoreAssembly(core) ||
            !SymbolEqualityComparer.Default.Equals(attributeClass, core.GetTypeByMetadataName("System.Runtime.CompilerServices.AsyncMethodBuilderAttribute")) ||
            selected[0].ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } definition ||
            definition.Arity != task.Arity || task.Arity == 1 && !definition.IsUnboundGenericType)
        { return false; }

        builder = task.Arity == 0 ? definition : definition.ConstructedFrom.Construct(task.TypeArguments[0]);
        return true;
    }

    internal static bool HasDirectTaskLikeStart(INamedTypeSymbol builder)
    {
        builder = RepositoryParameterGuard.NotNull(builder, nameof(builder));
        // An arbitrary Start can drop, replace or run the state machine more than once.
        // Match Start by the compiler's call shape; other Start overloads are not
        // candidates for the generated call, and a sealed builder or sealed
        // override cannot substitute a different Start implementation.
        var starts = builder.GetMembers("Start").OfType<IMethodSymbol>().Where(method =>
            method is { IsStatic: false, IsExtern: false, ReturnsVoid: true, Arity: 1, Parameters.Length: 1, DeclaringSyntaxReferences.Length: 1 } &&
            method.Parameters[0].RefKind == RefKind.Ref &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.TypeParameters[0]) &&
            method.TypeParameters[0].ConstraintTypes.Any(constraint => constraint is INamedTypeSymbol { ContainingAssembly: { } core } &&
                IsCoreAssembly(core) && SymbolEqualityComparer.Default.Equals(constraint, core.GetTypeByMetadataName("System.Runtime.CompilerServices.IAsyncStateMachine"))) &&
            (method is { IsVirtual: false, IsOverride: false } || method.IsSealed || builder.IsSealed) &&
            // Only the framework conditional attribute suppresses the call:
            // System.Diagnostics.ConditionalAttribute (pinned: dotnet/runtime
            // 9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3,
            // src/libraries/System.Private.CoreLib/src/System/Diagnostics/ConditionalAttribute.cs),
            // recognized by the compiler by full metadata name in the core
            // assembly, not by leaf name or a source-defined lookalike.
            !method.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                MetadataName: "ConditionalAttribute", ContainingType: null,
                ContainingNamespace: { Name: "Diagnostics", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            } conditional && IsCoreAssembly(conditional.ContainingAssembly)) &&
            method.DeclaringSyntaxReferences[0].GetSyntax() is MethodDeclarationSyntax).Take(2).ToArray();
        if (starts.Length != 1)
        { return false; }
        var syntax = (MethodDeclarationSyntax)starts[0].DeclaringSyntaxReferences[0].GetSyntax();
        var expression = syntax.ExpressionBody?.Expression ??
            (syntax.Body is { Statements.Count: 1 } body && body.Statements[0] is ExpressionStatementSyntax statement ? statement.Expression : null);
        return expression is InvocationExpressionSyntax
        {
            ArgumentList.Arguments.Count: 0,
            Expression: MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax receiver,
                Name: IdentifierNameSyntax { Identifier.ValueText: "MoveNext" }
            }
        } && receiver.Identifier.ValueText == starts[0].Parameters[0].Name;
    }

    internal static bool IsCustomTaskLike(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.ReturnType is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsRefLikeType: false } task ||
            IsTaskType(task) || !TryGetTaskLikeBuilder(method, out var builder) || builder == null ||
            !HasDirectTaskLikeStart(builder))
        { return false; }
        return builder.GetMembers("Task").OfType<IPropertySymbol>().Any(property =>
                !property.IsStatic && property.GetMethod != null && SymbolEqualityComparer.Default.Equals(property.Type, task)) &&
            builder.GetMembers("SetResult").OfType<IMethodSymbol>().Any(completion =>
                !completion.IsStatic && completion.ReturnsVoid && completion.Arity == 0 && completion.Parameters.Length == task.Arity &&
                (task.Arity == 0 || completion.Parameters[0].RefKind == RefKind.None &&
                    SymbolEqualityComparer.Default.Equals(completion.Parameters[0].Type, task.TypeArguments[0])));
    }
}
