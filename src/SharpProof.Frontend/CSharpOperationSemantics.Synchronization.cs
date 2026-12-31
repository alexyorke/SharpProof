namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsMonitorAttempt(IInvocationOperation invocation)
    {
        ArgumentNullGuard.NotNull(invocation, nameof(invocation));
        return IsMonitorShape(invocation) &&
            (SharesAssemblyWithObject(invocation) ||
                IsFrameworkMonitorAssembly(invocation.TargetMethod.ContainingType.ContainingAssembly.Identity));
    }

    private static bool SharesAssemblyWithObject(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        return SymbolEqualityComparer.Default.Equals(method.ContainingType.ContainingAssembly, method.Parameters[0].Type.ContainingAssembly);
    }

    private static bool IsMonitorShape(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        var owner = method.ContainingType;
        return method.IsStatic && method.ReturnsVoid && method.Name is "Enter" or "Exit" &&
            owner.MetadataName == "Monitor" && owner.ContainingType == null &&
            owner.ContainingNamespace is { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } &&
            owner.DeclaringSyntaxReferences.Length == 0 &&
            method.Parameters.Length >= 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
            (method.Parameters.Length == 1 && invocation.Arguments.Length == 1 ||
                invocation.IsImplicit && invocation.Syntax.AncestorsAndSelf().Any(syntax => syntax is Microsoft.CodeAnalysis.CSharp.Syntax.LockStatementSyntax) && method.Name == "Enter" &&
                method.Parameters.Length == 2 && invocation.Arguments.Length == 2 &&
                method.Parameters[1].RefKind == RefKind.Ref && method.Parameters[1].Type.SpecialType == SpecialType.System_Boolean &&
                invocation.Arguments[1].Value is ILocalReferenceOperation);
    }

    private static bool IsFrameworkMonitorAssembly(AssemblyIdentity identity)
    {
        return MatchesFrameworkAssembly(identity, s_frameworkMonitorAssemblies);
    }

    internal static bool IsFrameworkInterlocked(ITypeSymbol? type, Compilation? compilation)
    {
        return IsBoundFrameworkType(type, "System.Threading.Interlocked", compilation);
    }

    internal static bool IsFrameworkUnsafe(ITypeSymbol? type, Compilation? compilation)
    {
        return IsBoundFrameworkType(type, "System.Runtime.CompilerServices.Unsafe", compilation);
    }

    internal static bool IsFrameworkRefProducer(IMethodSymbol method, Compilation? compilation)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method is
        {
            IsStatic: true, MethodKind: MethodKind.Ordinary, IsVararg: false,
            DeclaringSyntaxReferences.IsEmpty: true
        } && (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            (IsFrameworkUnsafe(method.ContainingType, compilation) ||
                IsBoundFrameworkType(method.ContainingType, "System.Runtime.InteropServices.MemoryMarshal", compilation) ||
                IsBoundFrameworkType(method.ContainingType, "System.Runtime.InteropServices.CollectionsMarshal", compilation));
    }

    internal static bool HasThreadStaticAttribute(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return field.GetAttributes().Any(static attribute => IsThreadStaticAttribute(attribute.AttributeClass));
    }

    internal static bool HasThreadStaticAttribute(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        return property.GetAttributes().Any(static attribute => IsThreadStaticAttribute(attribute.AttributeClass));
    }

    private static bool IsThreadStaticAttribute(ITypeSymbol? attributeClass)
    {
        return attributeClass is
        {
            MetadataName: "ThreadStaticAttribute", ContainingType: null,
            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
        };
    }
}
