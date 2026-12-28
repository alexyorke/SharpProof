using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal enum CompilerSupport
{
    Unsupported,
    Supported
}

internal static class RoslynVersionCompatibility
{
    internal static CompilerSupport CheckDispatch(IOperation operation, Compilation? compilation)
    {
        ArgumentNullGuard.NotNull(operation, nameof(operation));
        if (operation is not IInvocationOperation { Syntax: InvocationExpressionSyntax syntax })
        { return CompilerSupport.Supported; }
        if (compilation == null || !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        {
            return syntax.SyntaxTree.Options.Features.Keys.Any(static key =>
                key.StartsWith("Interceptors", StringComparison.Ordinal))
                ? CompilerSupport.Unsupported : CompilerSupport.Supported;
        }

        var model = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        return model.GetInterceptorMethod(syntax) == null ? CompilerSupport.Supported : CompilerSupport.Unsupported;
    }

    private static readonly Func<SemanticModel, SemanticModel?>? LockModel = BindLockModel();

    internal static (CompilerSupport Support, SemanticModel? Model) GetLockModel(SemanticModel model)
        => GetLockModel(model, LockModel);

    internal static (CompilerSupport Support, SemanticModel? Model) GetLockModel(
        SemanticModel model, Func<SemanticModel, SemanticModel?>? create)
    {
        try
        {
            if (create?.Invoke(model) is { } result && result.Compilation == model.Compilation &&
                result.SyntaxTree == model.SyntaxTree)
            { return (CompilerSupport.Supported, result); }
            return (CompilerSupport.Unsupported, null);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is NotSupportedException)
        {
            return (CompilerSupport.Unsupported, null);
        }
    }

    private static Func<SemanticModel, SemanticModel?>? BindLockModel()
    {
        var compilation = typeof(Compilation);
        var options = compilation.Assembly.GetType("Microsoft.CodeAnalysis.SemanticModelOptions");
        if (options is not { IsEnum: true } || !Enum.IsDefined(options, "DisableNullableAnalysis"))
        { return null; }

        var method = compilation.GetMethod(nameof(Compilation.GetSemanticModel), [typeof(SyntaxTree), options]);
        if (method == null || method.ReturnType != typeof(SemanticModel))
        { return null; }

        var disableNullable = Enum.Parse(options, "DisableNullableAnalysis");
        return model => method.Invoke(model.Compilation, [model.SyntaxTree, disableNullable]) as SemanticModel;
    }
}
