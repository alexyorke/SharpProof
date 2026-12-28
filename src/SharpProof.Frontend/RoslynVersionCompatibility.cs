using System;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Bridges C# 14 Roslyn 4.14+ symbol/syntax APIs so the shipping frontend and
// analyzer assemblies compile against Roslyn 4.11 (.NET SDK 8.0.400+) while
// retaining full C# 14 support when hosted on Roslyn 4.14+ (.NET 9/10 SDK).
internal static class RoslynVersionCompatibility
{
    // These public APIs are experimental in the minimum supported Roslyn.
    // Bind them on the host, keeping the interceptor lookup strongly typed on the hot path.
    private delegate IMethodSymbol? InterceptorLookup(
        SemanticModel model, InvocationExpressionSyntax invocation, CancellationToken cancellationToken);

    private static readonly InterceptorLookup LookupInterceptor = (InterceptorLookup)
        typeof(Microsoft.CodeAnalysis.CSharp.CSharpExtensions)
            .GetMethod("GetInterceptorMethod", [typeof(SemanticModel), typeof(InvocationExpressionSyntax), typeof(CancellationToken)])!
            .CreateDelegate(typeof(InterceptorLookup));

    internal static bool HasInterceptor(SemanticModel model, InvocationExpressionSyntax invocation)
    {
        return LookupInterceptor(model, invocation, CancellationToken.None) != null;
    }

    internal static SemanticModel GetModelWithoutNullableAnalysis(SemanticModel model)
    {
        var options = typeof(Compilation).Assembly.GetType("Microsoft.CodeAnalysis.SemanticModelOptions", throwOnError: true)!;
        var getModel = typeof(Compilation).GetMethod(nameof(Compilation.GetSemanticModel), [typeof(SyntaxTree), options])!;
        return (SemanticModel)getModel.Invoke(model.Compilation,
            [model.SyntaxTree, Enum.Parse(options, "DisableNullableAnalysis")])!;
    }

    private static readonly PropertyInfo? IsExtensionProperty = FindProperty(typeof(INamedTypeSymbol), "IsExtension");
    private static readonly PropertyInfo? ExtensionParameterProperty = FindProperty(typeof(INamedTypeSymbol), "ExtensionParameter");
    private static readonly PropertyInfo? PartialImplementationPartProperty = FindProperty(typeof(IEventSymbol), "PartialImplementationPart");

    internal static bool IsExtension(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return IsExtensionProperty != null && (bool)IsExtensionProperty.GetValue(type)!;
    }

    internal static IParameterSymbol? ExtensionParameter(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return ExtensionParameterProperty?.GetValue(type) as IParameterSymbol;
    }

    internal static IEventSymbol? PartialImplementationPart(IEventSymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        return PartialImplementationPartProperty?.GetValue(symbol) as IEventSymbol;
    }

    internal static bool IsFieldExpression(SyntaxNode? node)
    {
        return node != null && string.Equals(node.GetType().Name, "FieldExpressionSyntax", StringComparison.Ordinal);
    }

    internal static PropertyInfo? FindProperty(Type type, string name)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        var direct = type.GetProperty(name);
        if (direct != null)
        {
            return direct;
        }

        foreach (var inherited in type.GetInterfaces())
        {
            var candidate = inherited.GetProperty(name);
            if (candidate != null)
            {
                return candidate;
            }
        }

        return null;
    }
}
