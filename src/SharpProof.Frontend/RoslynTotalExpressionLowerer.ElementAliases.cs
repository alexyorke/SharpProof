namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // The ref locals of this body that ElementAliasesOf admitted.
    internal ImmutableHashSet<ILocalSymbol> ElementAliasLocals { get; init; } =
        ImmutableHashSet<ILocalSymbol>.Empty.WithComparer(SymbolEqualityComparer.Default);
    private Dictionary<ILocalSymbol, IArrayElementReferenceOperation>? _elementAliases;

    // A ref local that is bound once, to an element of a one-dimensional array
    // of scalars, is that element for its whole lifetime: assigning the array
    // or index variable later does not move it. It is admitted only when every
    // use reads its value or assigns through it; any use that takes its
    // address, or that Roslyn captures before a branch, keeps the refusal.
    internal static ImmutableHashSet<ILocalSymbol> ElementAliasesOf(ControlFlowGraph graph, IMethodSymbol owner, Action spend)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        var bound = ImmutableHashSet.CreateBuilder<ILocalSymbol>(SymbolEqualityComparer.Default);
        var refused = ImmutableHashSet.CreateBuilder<ILocalSymbol>(SymbolEqualityComparer.Default);
        // Only a body that declares a ref local pays for the scan.
        if (owner.ReturnsByRef || owner.ReturnsByRefReadonly || !DeclaresRefLocal(graph.Root))
        { return bound.ToImmutable(); }
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            { Scan(root); }
            if (block.BranchValue is { } branch)
            { Scan(branch); }
        }
        bound.ExceptWith(refused);
        return bound.ToImmutable();

        void Scan(IOperation root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                spend();
                if (node is not ILocalReferenceOperation { Local.RefKind: not RefKind.None } use)
                { continue; }
                if (use.Parent is ISimpleAssignmentOperation { IsRef: true } binding && binding.Target == use)
                {
                    if (binding.Parent != null || !IsScalarElement(binding.Value, use.Local.Type) || !bound.Add(use.Local))
                    { refused.Add(use.Local); }
                }
                else if (!ReadsOrAssigns(use))
                { refused.Add(use.Local); }
            }
        }
    }

    private static bool DeclaresRefLocal(ControlFlowRegion region)
    {
        return region.Locals.Any(static local => local.RefKind != RefKind.None) || region.NestedRegions.Any(DeclaresRefLocal);
    }

    private static bool IsScalarElement(IOperation value, ITypeSymbol type)
    {
        return value is IArrayElementReferenceOperation { Indices.Length: 1 } access &&
            access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.IsValueType: true } array &&
            CSharpOperationSemantics.IsScalar(array.ElementType) && CSharpOperationSemantics.IsModeledElementAccess(access) &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, type);
    }

    private static bool ReadsOrAssigns(ILocalReferenceOperation use)
    {
        return use.Parent switch
        {
            null or IBinaryOperation or IUnaryOperation or IConversionOperation or IArrayElementReferenceOperation or
                ICompoundAssignmentOperation or IIncrementOrDecrementOperation => true,
            // An `in` parameter would hold the element, not its value.
            IArgumentOperation argument => argument.Parameter?.RefKind == RefKind.None,
            ISimpleAssignmentOperation assignment => !assignment.IsRef,
            _ => false
        };
    }

    // Binding evaluates the array and the index once and applies the null and
    // bounds checks there. A later use is the same element access over those
    // held values, so it reads and writes the same memory as any other name
    // for the array.
    private TotalBodyValue? ElementAliasBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ElementAliasLocals.IsEmpty)
        { return null; }
        if (operation is ISimpleAssignmentOperation
            {
                IsRef: true, Target: ILocalReferenceOperation declared, Value: IArrayElementReferenceOperation element
            } && ElementAliasLocals.Contains(declared.Local))
        {
            var array = PinStoreReceiver(element.ArrayReference, block);
            if (!array.Classification.IsExact)
            { return Approximate(operation, array.Continuation, array.Classification.Abstention); }
            var index = PinStoreReceiver(element.Indices[0], array.Continuation);
            if (!index.Classification.IsExact)
            { return Approximate(operation, index.Continuation, index.Classification.Abstention); }
            (_elementAliases ??= new(SymbolEqualityComparer.Default))[declared.Local] = element;
            return ElementAccess(element, null, index.Continuation, depth, addressOnly: true);
        }
        var use = operation switch
        {
            ILocalReferenceOperation read => read,
            ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation target } => target,
            ICompoundAssignmentOperation { Target: ILocalReferenceOperation target } => target,
            IIncrementOrDecrementOperation { Target: ILocalReferenceOperation target } => target,
            _ => null
        };
        return use != null && _elementAliases != null && _elementAliases.TryGetValue(use.Local, out var access)
            ? ElementAccess(access, operation is ILocalReferenceOperation ? null : operation, block, depth)
            : null;
    }
}
