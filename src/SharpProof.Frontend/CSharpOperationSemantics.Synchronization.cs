namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsMonitorAttempt(IInvocationOperation invocation)
    {
        ArgumentNullGuard.NotNull(invocation, nameof(invocation));
        var method = invocation.TargetMethod;
        var owner = method.ContainingType;
        return method.IsStatic && method.ReturnsVoid && method.Name is "Enter" or "Exit" &&
            owner.MetadataName == "Monitor" && owner.ContainingType == null &&
            owner.ContainingNamespace is { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } &&
            owner.DeclaringSyntaxReferences.Length == 0 &&
            method.Parameters.Length >= 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
            (SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, method.Parameters[0].Type.ContainingAssembly) ||
                IsFrameworkMonitorAssembly(owner.ContainingAssembly.Identity)) &&
            (method.Parameters.Length == 1 && invocation.Arguments.Length == 1 ||
                invocation.IsImplicit && invocation.Syntax.AncestorsAndSelf().Any(syntax => syntax is Microsoft.CodeAnalysis.CSharp.Syntax.LockStatementSyntax) && method.Name == "Enter" &&
                method.Parameters.Length == 2 && invocation.Arguments.Length == 2 &&
                method.Parameters[1].RefKind == RefKind.Ref && method.Parameters[1].Type.SpecialType == SpecialType.System_Boolean &&
                invocation.Arguments[1].Value is ILocalReferenceOperation);
    }

    // A project compiled against reference assemblies finds Monitor in System.Threading, apart from the
    // assembly that defines object, so the one-assembly test alone refuses every lock statement of a modern
    // target. These are the framework assemblies that declare it, by name and public key token.
    private static bool IsFrameworkMonitorAssembly(AssemblyIdentity identity)
    {
        return identity.Name switch
        {
            "System.Private.CoreLib" => identity.PublicKeyToken.SequenceEqual(CoreLibToken),
            "mscorlib" => identity.PublicKeyToken.SequenceEqual(EcmaToken),
            "System.Threading" => identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            "netstandard" => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            _ => false
        };
    }

    // An interceptor replaces the bound call at run time, so the lowering
    // cannot use the bound target. Without a compilation to ask, any call in a
    // tree that may be intercepted is treated as intercepted.
    internal static bool IsIntercepted(IOperation operation, Compilation? compilation)
    {
        ArgumentNullGuard.NotNull(operation, nameof(operation));
        if (operation is not IInvocationOperation { Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax })
        { return false; }
        if (compilation == null || !compilation.SyntaxTrees.Contains(syntax.SyntaxTree))
        {
            return syntax.SyntaxTree.Options.Features.Keys.Any(static feature =>
                feature.StartsWith("Interceptors", StringComparison.Ordinal));
        }
        return Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetInterceptorMethod(
            Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree), syntax) != null;
    }
}
