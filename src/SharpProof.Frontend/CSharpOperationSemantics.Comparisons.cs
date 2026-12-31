namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsNativeIntegerComparison(IBinaryOperation binary)
    {
        binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
        return binary is
        {
            IsLifted: false, OperatorMethod: null, Type.SpecialType: SpecialType.System_Boolean,
            LeftOperand.Type: { IsNativeIntegerType: true, SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } left,
            RightOperand.Type: { IsNativeIntegerType: true } right,
            OperatorKind: BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual
        } && left.SpecialType == right.SpecialType;
    }

    internal static bool IsIntegerCompareTo(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsStatic && method.Name == "CompareTo" && method.DeclaringSyntaxReferences.IsEmpty &&
            method.ReturnType.SpecialType == SpecialType.System_Int32 && method.Parameters.Length == 1 &&
            method.Parameters[0].RefKind == RefKind.None &&
            IsComparisonIntegerType(method.ContainingType) &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType);
    }

    internal static bool HasRefComparableReceiver(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        return invocation.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax
        { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax member } &&
            member.Expression.DescendantNodesAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax>().Any();
    }

    internal static bool IsFrameworkComparerType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, Arity: 1 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            ImplementsFrameworkGenericInterface(named, "IComparer`1", 1) &&
            named.GetMembers("Default").OfType<IPropertySymbol>().Any(property =>
                property.IsStatic && property.Parameters.IsEmpty && property.GetMethod != null &&
                SymbolEqualityComparer.Default.Equals(property.Type, named));
    }

    internal static bool IsGenericComparableDeclaration(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsStatic && method.Name == "CompareTo" && method.Parameters.Length == 1 &&
            method.Parameters[0].RefKind == RefKind.None &&
            method.ReturnType.SpecialType == SpecialType.System_Int32 && IsFrameworkCollectionMember(method) &&
            method.ContainingType is { TypeKind: TypeKind.Interface, Arity: 1, MetadataName: "IComparable`1", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } &&
            SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType.TypeArguments[0]);
    }

    internal static bool IsIntegerComparerDeclaration(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsStatic && method.Name == "Compare" && method.Parameters.Length == 2 &&
            method.ReturnType.SpecialType == SpecialType.System_Int32 &&
            IsFrameworkComparerType(method.ContainingType) &&
            IsFrameworkCollectionMember(method) &&
            method.Parameters.All(parameter => parameter.RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, method.ContainingType.TypeArguments[0]));
    }

    internal static bool IsComparisonIntegerType(ITypeSymbol? type)
    {
        return type != null && TryGetScalarInteger(type.SpecialType, out _);
    }

    internal static ITypeSymbol? DefaultComparerElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IPropertyReferenceOperation
        {
            Instance: null, Arguments.Length: 0,
            Property: { IsStatic: true, Name: "Default", GetMethod: { } getter }
        } property && IsFrameworkCollectionMember(getter) &&
            property.Type is INamedTypeSymbol { TypeArguments.Length: 1 } type &&
            IsFrameworkComparerType(type) &&
            SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, type) ? type.TypeArguments[0] : null;
    }

    internal static bool IsDefaultComparerValueDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var getter = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        return getter is { IsStatic: true, Parameters.Length: 0, AssociatedSymbol: IPropertySymbol { Name: "Default" } } &&
            IsFrameworkComparerType(getter.ContainingType) &&
            IsFrameworkCollectionMember(getter) && getter.ContainingAssembly.Identity.Version.Major == 10 &&
            getter.ContainingType.BaseType?.SpecialType == SpecialType.System_Object &&
            SymbolEqualityComparer.Default.Equals(getter.ReturnType, getter.ContainingType);
    }

    internal static bool IsNonnegativeCollectionCount(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.IsStatic || method.IsVirtual || !method.Parameters.IsEmpty ||
            method.ReturnType.SpecialType != SpecialType.System_Int32 ||
            !IsFrameworkCollectionMember(method) ||
            method.AssociatedSymbol is not IPropertySymbol { Name: "Count", Parameters.IsEmpty: true })
        { return false; }
        var containing = method.ContainingType;
        return IsFrameworkSequenceType(containing) || IsFrameworkFifoQueueType(containing) || IsFrameworkLifoStackType(containing);
    }

    private static bool IsFrameworkCollectionMember(IMethodSymbol method)
    {
        return method.DeclaringSyntaxReferences.IsEmpty &&
            MatchesFrameworkAssembly(method.ContainingAssembly.Identity, s_frameworkAssemblies);
    }

    private static bool MatchesFrameworkAssembly(AssemblyIdentity identity, (string Name, byte[] Token)[] knownAssemblies)
    {
        foreach (var known in knownAssemblies)
        {
            if (identity.Name == known.Name && identity.PublicKeyToken.SequenceEqual(known.Token))
            { return true; }
        }
        return false;
    }

    private static readonly byte[] CoreLibToken = [0x7c, 0xec, 0x85, 0xd7, 0xbe, 0xa7, 0x79, 0x8e];
    private static readonly byte[] EcmaToken = [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89];
    private static readonly byte[] MicrosoftToken = [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a];
    private static readonly byte[] NetStandardToken = [0xcc, 0x7b, 0x13, 0xff, 0xcd, 0x2d, 0xdd, 0x51];

    private static readonly (string Name, byte[] Token)[] s_frameworkAssemblies =
    [
        ("System.Private.CoreLib", CoreLibToken), ("mscorlib", EcmaToken), ("System", EcmaToken),
        ("System.Runtime", MicrosoftToken), ("System.Collections", MicrosoftToken), ("netstandard", NetStandardToken)
    ];

    private static readonly (string Name, byte[] Token)[] s_frameworkMonitorAssemblies =
    [
        ("System.Private.CoreLib", CoreLibToken), ("mscorlib", EcmaToken),
        ("System.Threading", MicrosoftToken), ("netstandard", NetStandardToken)
    ];

    internal static bool HasIntegerComparisonOperands(IrFactory factory, IrTerm left, IrTerm right)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return left.Type == right.Type && factory.GetTypeInfo(left.Type).Kind == IrTypeKind.Integer;
    }

    internal static IrTerm IntegerComparison(IrFactory factory, IrTerm left, IrTerm right)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        if (factory.GetTypeInfo(left.Type) is { Kind: IrTypeKind.Integer, Width: < 32 })
        { return factory.Binary(IrBinaryOperator.Subtract, factory.Cast(factory.IntegerType, left), factory.Cast(factory.IntegerType, right)); }
        return factory.Conditional(factory.Binary(IrBinaryOperator.LessThan, left, right), factory.Integer(-1),
            factory.Conditional(factory.Binary(IrBinaryOperator.GreaterThan, left, right), factory.Integer(1), factory.Integer(0)));
    }
}
