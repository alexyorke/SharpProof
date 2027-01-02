namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // An atomic update of a captured counter cell: a by-ref Int32/UInt32/
    // Int64/UInt64 local passed to a pinned framework Interlocked method
    // (bound through IsFrameworkInterlocked to the compilation's framework
    // reference assembly) whose first parameter is ref of the cell type,
    // whose remaining parameters are by-value of that type, and which
    // returns that type. On the pinned runtime reference surface those
    // shapes are exactly the mutating Interlocked updates - Increment and
    // Decrement, Add, And, Or, Exchange, and CompareExchange, including
    // generic instantiations at these types - while Read(ref readonly
    // Int64) is excluded by the RefKind.Ref requirement. No method name
    // is consulted, so a source-defined lookalike cannot qualify: the
    // containing type must be the bound framework type.
    private static bool IsAtomicCounterUpdate(IOperation operation, Compilation compilation)
    {
        if (operation is not ILocalReferenceOperation
            {
                Local.RefKind: RefKind.None,
                Type.SpecialType: SpecialType.System_Int32 or SpecialType.System_UInt32 or
                    SpecialType.System_Int64 or SpecialType.System_UInt64
            } local ||
            operation.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.Ref } argument ||
            argument.Parent is not IInvocationOperation { TargetMethod: { } method } ||
            method is not { IsStatic: true, MethodKind: MethodKind.Ordinary, DeclaringSyntaxReferences.IsEmpty: true } ||
            method.Parameters.Length == 0 ||
            method.Parameters[0].RefKind != RefKind.Ref ||
            method.Parameters[0].Type?.SpecialType != local.Type?.SpecialType ||
            method.ReturnType?.SpecialType != local.Type?.SpecialType ||
            method.Parameters.Skip(1).Any(parameter => parameter.RefKind != RefKind.None ||
                parameter.Type?.SpecialType != local.Type?.SpecialType))
        { return false; }
        return CSharpOperationSemantics.IsFrameworkInterlocked(method.ContainingType, compilation);
    }

    internal static bool? LocalFunctionGroupCaptures(IDelegateCreationOperation creation, IMethodSymbol owner,
        Compilation? compilation, Action spend, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (creation.Type is not { TypeKind: TypeKind.Delegate } delegateType)
        { return null; }
        var newShape = false;
        var writesCaptures = false;
        var unreadWrites = ImmutableArray<ISymbol>.Empty;
        var referenceWrites = ImmutableArray<ISymbol>.Empty;
        return Captures(creation.Target, delegateType, compilation, cancellationToken, ref newShape, ref writesCaptures,
            ref unreadWrites, ref referenceWrites, owner, spend) is { } captures && unreadWrites.IsEmpty
            ? captures : null;
    }
}
