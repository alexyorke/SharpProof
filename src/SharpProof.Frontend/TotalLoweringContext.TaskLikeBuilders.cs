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
        AttributeData? selected = null;
        foreach (var attribute in attributes)
        {
            if (!IsMethodBuilderAttribute(attribute))
            { continue; }
            if (selected != null)
            { return false; }
            selected = attribute;
        }
        if (selected is not { AttributeClass: { ContainingAssembly: { } core } attributeClass, ConstructorArguments.Length: 1 } ||
            !IsCoreAssembly(core) ||
            !SymbolEqualityComparer.Default.Equals(attributeClass, core.GetTypeByMetadataName("System.Runtime.CompilerServices.AsyncMethodBuilderAttribute")) ||
            selected.ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } definition ||
            definition.Arity != task.Arity || task.Arity == 1 && !definition.IsUnboundGenericType)
        { return false; }

        builder = task.Arity == 0 ? definition : definition.ConstructedFrom.Construct(task.TypeArguments[0]);
        return true;
    }

    internal static bool HasDirectTaskLikeStart(INamedTypeSymbol builder)
    {
        builder = RepositoryParameterGuard.NotNull(builder, nameof(builder));
        // An arbitrary Start can drop, replace or run the state machine more than once.
        var starts = builder.GetMembers("Start");
        if (starts.Length != 1 || starts[0] is not IMethodSymbol
            {
                IsStatic: false, IsExtern: false, IsVirtual: false, IsOverride: false, IsAbstract: false,
                ReturnsVoid: true, Arity: 1, Parameters.Length: 1,
                DeclaringSyntaxReferences.Length: 1, PartialDefinitionPart: null, PartialImplementationPart: null
            } start ||
            start.Parameters[0] is not { RefKind: RefKind.Ref } parameter ||
            start.TypeParameters[0] is not { ConstraintTypes.Length: 1 } state ||
            state.ConstraintTypes[0] is not INamedTypeSymbol { ContainingAssembly: { } core } constraint ||
            !SymbolEqualityComparer.Default.Equals(parameter.Type, state) ||
            !IsCoreAssembly(core) ||
            !SymbolEqualityComparer.Default.Equals(constraint, core.GetTypeByMetadataName("System.Runtime.CompilerServices.IAsyncStateMachine")) ||
            // Only the framework conditional attribute suppresses the call:
            // System.Diagnostics.ConditionalAttribute (pinned: dotnet/runtime
            // 9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3,
            // src/libraries/System.Private.CoreLib/src/System/Diagnostics/ConditionalAttribute.cs),
            // recognized by the compiler by full metadata name in the core
            // assembly, not by leaf name or a source-defined lookalike.
            start.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                MetadataName: "ConditionalAttribute", ContainingType: null,
                ContainingNamespace: { Name: "Diagnostics", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            } conditional && IsCoreAssembly(conditional.ContainingAssembly)) ||
            start.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax syntax)
        { return false; }

        var expression = syntax.ExpressionBody?.Expression;
        if (syntax.Body is { Statements.Count: 1 } body && body.Statements[0] is ExpressionStatementSyntax statement)
        { expression = statement.Expression; }
        return expression is InvocationExpressionSyntax
        {
            ArgumentList.Arguments.Count: 0,
            Expression: MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax receiver,
                Name: IdentifierNameSyntax { Identifier.ValueText: "MoveNext" }
            }
        } && receiver.Identifier.ValueText == parameter.Name;
    }

    internal static bool IsCustomTaskLike(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // A fieldless completion token has no instance data to publish as a result;
        // the builder's SetResult and the havoc after completion publish it instead.
        return method.ReturnType is INamedTypeSymbol task &&
            (task.TypeKind == TypeKind.Class ||
                task is { TypeKind: TypeKind.Struct, Arity: <= 1, IsRefLikeType: false, DeclaringSyntaxReferences.IsEmpty: false } &&
                !task.GetMembers().OfType<IFieldSymbol>().Any(static field => !field.IsStatic)) &&
            TryGetTaskLikeCompletion(method, out _, out _);
    }

    internal static bool TryGetTaskLikeCompletion(IMethodSymbol method, out IPropertySymbol? taskProperty, out IMethodSymbol? result)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        taskProperty = null;
        result = null;
        if (method.ReturnType is not INamedTypeSymbol task ||
            IsTaskType(task) || !TryGetTaskLikeBuilder(method, out var builder) || builder == null ||
            !HasDirectTaskLikeStart(builder))
        { return false; }
        var properties = builder.GetMembers("Task");
        var completions = builder.GetMembers("SetResult");
        if (properties.Length != 1 || properties[0] is not IPropertySymbol { IsStatic: false, GetMethod: not null } property ||
            !SymbolEqualityComparer.Default.Equals(property.Type, task) ||
            completions.Length != 1 || completions[0] is not IMethodSymbol { IsStatic: false, ReturnsVoid: true, Arity: 0 } completion ||
            completion.Parameters.Length != task.Arity ||
            task.Arity == 1 && (completion.Parameters[0].RefKind != RefKind.None ||
                !SymbolEqualityComparer.Default.Equals(completion.Parameters[0].Type, task.TypeArguments[0])))
        { return false; }
        taskProperty = property;
        result = completion;
        return true;
    }
}
