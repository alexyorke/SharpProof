namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal sealed class RefLocalBinding(Dictionary<ILocalReferenceOperation, IOperation> targets)
    {
        internal IOperation? TargetOf(ILocalReferenceOperation reference) =>
            targets.TryGetValue(reference, out var target) ? target : null;
    }

    private readonly record struct RefLocalAccess(BasicBlock Block, ILocalReferenceOperation Reference, IOperation? Binding);

    internal ImmutableDictionary<ILocalSymbol, RefLocalBinding> ElementAliasLocals { get; init; } =
        ImmutableDictionary<ILocalSymbol, RefLocalBinding>.Empty.WithComparers(SymbolEqualityComparer.Default);
    private Dictionary<IOperation, Place?>? _boundAliases;

    // A copy uses the source's binding at the copy, even if the source is rebound later.
    private IOperation? RefTarget(ILocalReferenceOperation use)
    {
        HashSet<ILocalReferenceOperation>? seen = null;
        while (ElementAliasLocals.TryGetValue(use.Local, out var binding))
        {
            var target = binding.TargetOf(use);
            if (target is not ILocalReferenceOperation { Local.RefKind: not RefKind.None } source)
            { return target; }
            Spend?.Invoke();
            if (!(seen ??= []).Add(use))
            { return null; }
            use = source;
        }
        return null;
    }

    internal static ImmutableDictionary<ILocalSymbol, RefLocalBinding> ElementAliasesOf(
        ControlFlowGraph graph, TotalLoweringContext context, Action spend)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        context = RepositoryParameterGuard.NotNull(context, nameof(context));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        var owner = context.Target;
        var bound = ImmutableDictionary.CreateBuilder<ILocalSymbol, RefLocalBinding>(SymbolEqualityComparer.Default);
        var refused = ImmutableHashSet.CreateBuilder<ILocalSymbol>(SymbolEqualityComparer.Default);
        if ((owner.ReturnsByRef || owner.ReturnsByRefReadonly) && !context.ProjectsReferenceReturn || !DeclaresRefLocal(graph.Root))
        { return bound.ToImmutable(); }

        var ownerCaptured = context.OwnerCapturedStorage(spend);
        var captureCounts = new Dictionary<CaptureId, int>();
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            { CollectGraphFacts(root); }
            if (block.BranchValue is { } branch)
            { CollectGraphFacts(branch); }
        }

        var written = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var accesses = new Dictionary<ILocalSymbol, List<RefLocalAccess>>(SymbolEqualityComparer.Default);
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.Operations)
            { Scan(block, root); }
            if (block.BranchValue is { } branch)
            { Scan(block, branch); }
        }

        foreach (var entry in accesses)
        {
            var local = entry.Key;
            var uses = entry.Value;
            if (refused.Contains(local))
            { continue; }
            if (written.Contains(local) && (local.RefKind != RefKind.Ref ||
                uses.Any(access => access.Binding is IFieldReferenceOperation field &&
                    (field.Field.IsReadOnly || !(CSharpOperationSemantics.IsSupportedFieldWrite(field.Field, owner.ContainingAssembly) ||
                        IsSupportedStructFieldTarget(field, context, ownerCaptured, writable: true))))))
            { continue; }
            if (PlanRefLocal(uses, spend) is { } binding)
            { bound.Add(local, binding); }
        }
        return bound.ToImmutable();

        void CollectGraphFacts(IOperation root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                spend();
                if (node is IFlowCaptureOperation capture)
                {
                    captureCounts[capture.Id] = captureCounts.TryGetValue(capture.Id, out var count) ? count + 1 : 1;
                }
            }
        }

        void Scan(BasicBlock block, IOperation root)
        {
            RefLocalAccess? assignment = null;
            foreach (var node in root.DescendantsAndSelf())
            {
                spend();
                if (node is not ILocalReferenceOperation { Local.RefKind: not RefKind.None } use)
                { continue; }
                if (use.Parent is { } binding && context.Core(binding) is { Kind: CoreKind.Address, First: { } target, Second: { } source } &&
                    target == use)
                {
                    if (binding.Parent is not (null or IExpressionStatementOperation { Parent: null }) ||
                        !IsSupportedRefTarget(source, use.Local, context, ownerCaptured))
                    { refused.Add(use.Local); }
                    else
                    { assignment = new(block, use, source); }
                }
                else if (!IsSupportedRefUse(use, context, captureCounts, out var writes))
                { refused.Add(use.Local); }
                else
                {
                    if (writes)
                    { written.Add(use.Local); }
                    Record(new(block, use, null));
                }
            }
            // A rebind can read the previous location in its receiver or index.
            if (assignment is { } assigned)
            { Record(assigned); }
        }

        void Record(RefLocalAccess access)
        {
            var local = access.Reference.Local;
            if (!accesses.TryGetValue(local, out var uses))
            { accesses.Add(local, uses = []); }
            uses.Add(access);
        }
    }

    private static RefLocalBinding? PlanRefLocal(List<RefLocalAccess> uses, Action spend)
    {
        var bindings = uses.Where(static access => access.Binding != null).ToArray();
        if (bindings.Length == 0)
        { return null; }
        var soleBinding = bindings.Length == 1 ? bindings[0].Binding : null;
        var exits = new Dictionary<int, IOperation>();
        foreach (var binding in bindings)
        {
            spend();
            exits[binding.Block.Ordinal] = binding.Binding!;
        }

        var targets = new Dictionary<ILocalReferenceOperation, IOperation>();
        BasicBlock? current = null;
        IOperation? active = null;
        foreach (var access in uses)
        {
            if (access.Block != current)
            {
                current = access.Block;
                active = soleBinding;
            }
            active = access.Binding ?? active ?? ReachingBinding(access.Block, exits, spend);
            if (active == null)
            { return null; }
            targets.Add(access.Reference, active);
        }
        return new(targets);
    }

    private static IOperation? ReachingBinding(BasicBlock block, Dictionary<int, IOperation> exits, Action spend)
    {
        // Stop at the last binding on each incoming path, including loop back edges.
        IOperation? result = null;
        var pending = new Stack<BasicBlock>();
        var seen = new HashSet<BasicBlock>();
        pending.Push(block);
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            { continue; }
            if (current.Predecessors.IsEmpty)
            { return null; }
            // A back edge into a handler does not account for its first entry.
            for (var region = current.EnclosingRegion; region != null && region.FirstBlockOrdinal == current.Ordinal; region = region.EnclosingRegion)
            {
                spend();
                if (region.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.Filter or ControlFlowRegionKind.Finally)
                { return null; }
            }
            foreach (var predecessor in current.Predecessors)
            {
                spend();
                // A normal edge skips the blocks that execute its cleanup.
                foreach (var cleanup in predecessor.FinallyRegions)
                {
                    for (var ordinal = cleanup.FirstBlockOrdinal; ordinal <= cleanup.LastBlockOrdinal; ordinal++)
                    {
                        spend();
                        if (exits.ContainsKey(ordinal))
                        { return null; }
                    }
                }
                if (exits.TryGetValue(predecessor.Source.Ordinal, out var target))
                {
                    if (result != null && result != target)
                    { return null; }
                    result = target;
                }
                else
                { pending.Push(predecessor.Source); }
            }
        }
        return result;
    }

    private static bool DeclaresRefLocal(ControlFlowRegion region)
    {
        return region.Locals.Any(static local => local.RefKind != RefKind.None) || region.NestedRegions.Any(DeclaresRefLocal);
    }

    private static bool IsSupportedRefTarget(IOperation value, ILocalSymbol local, TotalLoweringContext context,
        ImmutableArray<ISymbol> capturedSymbols)
    {
        var type = local.Type;
        if (!CSharpOperationSemantics.IsAdmittedReferenceReturnType(type) ||
            !SymbolEqualityComparer.Default.Equals(value.Type, type))
        { return false; }

        switch (value)
        {
            case IArrayElementReferenceOperation access:
                return CSharpOperationSemantics.IsModeledElementAccess(access);

            case IFieldReferenceOperation field:
                if (field.Field.RefKind != RefKind.None || field.Field.IsConst || field.Field.IsVolatile ||
                    field.Field.IsFixedSizeBuffer || !CSharpOperationSemantics.HasIndependentFieldStorage(field.Field))
                { return false; }
                if (field.Field.IsStatic)
                { return CSharpOperationSemantics.IsSupportedFieldRead(field.Field); }
                return field.Instance != null && field.Field.ContainingType.IsReferenceType ||
                    IsSupportedStructFieldTarget(field, context, capturedSymbols, writable: local.RefKind == RefKind.Ref);

            case IInvocationOperation or IPropertyReferenceOperation:
                return ReferenceMember(value) is { Method: var method } && !IsSharpProofApi(method.ContainingNamespace) &&
                    (method.ReturnsByRef || local.RefKind == RefKind.RefReadOnly);

            case ILocalReferenceOperation { Local: { IsConst: false, IsFixed: false, IsForEach: false, IsUsing: false } targetLocal }:
                return !capturedSymbols.IsDefault &&
                    SymbolEqualityComparer.Default.Equals(targetLocal.ContainingSymbol, context.Target) &&
                    !capturedSymbols.Contains(targetLocal, SymbolEqualityComparer.Default);

            case IParameterReferenceOperation:
                return IsSupportedRoot(value, context, capturedSymbols, local.RefKind == RefKind.Ref, restrictParameterType: true);

            default:
                return false;
        }
    }

    private static bool IsSupportedRoot(IOperation root, TotalLoweringContext context,
        ImmutableArray<ISymbol> capturedSymbols, bool writable, bool restrictParameterType = false)
    {
        return root switch
        {
            ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsConst: false, IsFixed: false, IsForEach: false, IsUsing: false } targetLocal } =>
                !capturedSymbols.IsDefault && SymbolEqualityComparer.Default.Equals(targetLocal.ContainingSymbol, context.Target) &&
                !capturedSymbols.Contains(targetLocal, SymbolEqualityComparer.Default),
            IParameterReferenceOperation { Parameter: { IsThis: false } targetParam } =>
                !capturedSymbols.IsDefault && context.OwnsParameter(targetParam) &&
                !capturedSymbols.Contains(targetParam, SymbolEqualityComparer.Default) &&
                (targetParam.RefKind == RefKind.None || context.HasPrivateOutputSlot(targetParam) ||
                    (!restrictParameterType || CSharpOperationSemantics.IsScalar(targetParam.Type) ||
                        targetParam.Type.SpecialType is SpecialType.System_Single or SpecialType.System_Double ||
                        targetParam.Type.IsReferenceType || CSharpOperationSemantics.IsPointerType(targetParam.Type)) &&
                    (writable && context.IsWritableRootReference(targetParam) ||
                        !writable && (context.IsWritableRootReference(targetParam) || targetParam.RefKind.IsReadOnlyParameter()))),
            IFieldReferenceOperation { Field: { IsStatic: false, IsConst: false, IsReadOnly: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None, ContainingType.IsReferenceType: true } ownerField, Instance: not null } =>
                CSharpOperationSemantics.HasIndependentFieldStorage(ownerField),
            _ => false
        };
    }

    private static IOperation? StructFieldChainRoot(IFieldReferenceOperation field, Func<IFieldSymbol, bool> memberAdmitted)
    {
        IOperation? current = field;
        while (current is IFieldReferenceOperation access && access.Field.ContainingType.TypeKind == TypeKind.Struct &&
            memberAdmitted(access.Field))
        { current = access.Instance; }
        return current is IFieldReferenceOperation { Field.ContainingType.TypeKind: TypeKind.Struct } ? null : current;
    }

    private static bool IsSupportedStructFieldTarget(IFieldReferenceOperation field, TotalLoweringContext context,
        ImmutableArray<ISymbol> capturedSymbols, bool writable)
    {
        if (StructArrayElement(field, writable) != null)
        { return true; }
        return StructFieldChainRoot(field, static member =>
            member is { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false,
                    RefKind: RefKind.None, IsReadOnly: false } &&
            !member.ContainingType.IsReadOnly &&
            CSharpOperationSemantics.IsModeledStruct(member.ContainingType) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(member)) is { } root &&
            IsSupportedRoot(root, context, capturedSymbols, writable);
    }

    private static IArrayElementReferenceOperation? StructArrayElement(IFieldReferenceOperation field, bool writable = false)
    {
        return StructFieldChainRoot(field, member =>
            member is { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false,
                    RefKind: RefKind.None, ContainingType.TypeKind: TypeKind.Struct } &&
            (!writable || !member.IsReadOnly) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(member)) is IArrayElementReferenceOperation { Type.TypeKind: TypeKind.Struct } element &&
            CSharpOperationSemantics.IsModeledElementAccess(element) ? element : null;
    }

    private static bool IsSupportedRefUse(ILocalReferenceOperation use, TotalLoweringContext context,
        Dictionary<CaptureId, int> captureCounts, out bool writes)
    {
        writes = false;
        IOperation current = use;
        while (current.Parent is IParenthesizedOperation parenthesized)
        { current = parenthesized; }

        switch (current.Parent)
        {
            case null:
            case IReturnOperation:
            case IConditionalOperation conditional when conditional.Condition == current:
                return true;

            case ISimpleAssignmentOperation { IsRef: true, Target: ILocalReferenceOperation copy }:
                writes = copy.Local.RefKind == RefKind.Ref;
                return copy.Local.RefKind != RefKind.None && (!writes || use.Local.RefKind == RefKind.Ref);

            case { } parent when context.Core(parent) is { Kind: CoreKind.Store or CoreKind.Update, First: { } target } && target == current:
                writes = true;
                return use.Local.RefKind == RefKind.Ref;

            case IFlowCaptureOperation capture when capture.Value == current:
                if (context.CaptureUse(capture.Id) is not (CoreKind.Store or CoreKind.Update))
                { return true; }
                writes = true;
                return use.Local.RefKind == RefKind.Ref &&
                    captureCounts.TryGetValue(capture.Id, out var count) && count == 1;

            case IFieldReferenceOperation field when field.Instance == current:
                if (use.Local.Type.IsReferenceType)
                { return true; }
                return IsSupportedStructFieldRefUse(use, field, out writes);

            case IPropertyReferenceOperation property when property.Instance == current:
            case IInvocationOperation invocation when invocation.Instance == current:
                if (use.Local.Type.IsReferenceType)
                { return true; }
                var getter = current.Parent as IPropertyReferenceOperation;
                if (getter != null && IsMutatingParent(getter))
                { return false; }
                var method = getter?.Property.GetMethod ?? (current.Parent as IInvocationOperation)?.TargetMethod;
                writes = method?.IsReadOnly != true && !use.Local.Type.IsReadOnly && !CSharpOperationSemantics.IsScalar(use.Local.Type);
                return !writes || use.Local.RefKind == RefKind.Ref && CSharpOperationSemantics.IsModeledStruct(use.Local.Type);

            default:
                return IsValueUse(current, context.Target);
        }
    }

    private static bool IsSupportedStructFieldRefUse(ILocalReferenceOperation use, IFieldReferenceOperation field, out bool writes)
    {
        writes = false;
        var current = field;
        while (true)
        {
            if (current.Field.IsStatic || current.Field.IsVolatile || current.Field.IsFixedSizeBuffer ||
                current.Field.RefKind != RefKind.None)
            { return false; }
            if (current.Parent is IFieldReferenceOperation outer && outer.Instance == current)
            {
                current = outer;
                continue;
            }
            break;
        }
        switch (current.Parent)
        {
            case ISimpleAssignmentOperation assignment when assignment.Target == current:
                if (assignment.IsRef || current.Field.IsReadOnly || use.Local.RefKind != RefKind.Ref)
                { return false; }
                writes = true;
                return true;

            case ICompoundAssignmentOperation compound when compound.Target == current:
            case IIncrementOrDecrementOperation increment when increment.Target == current:
                if (current.Field.IsReadOnly || use.Local.RefKind != RefKind.Ref)
                { return false; }
                writes = true;
                return true;

            case IArgumentOperation { Parameter.RefKind: not RefKind.None }:
            case IAddressOfOperation:
                return false;

            default:
                return true;
        }
    }

    private static bool IsMutatingParent(IOperation operation)
    {
        return operation.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == operation || assignment is ISimpleAssignmentOperation { IsRef: true },
            IIncrementOrDecrementOperation increment => increment.Target == operation,
            IArgumentOperation { Parameter.RefKind: not RefKind.None } => true,
            IAddressOfOperation => true,
            _ => false
        };
    }

    private TotalBodyValue? ElementAliasBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ElementAliasLocals.IsEmpty)
        { return null; }

        var core = _context.Core(operation);
        if (core is { Kind: CoreKind.Address, First: ILocalReferenceOperation declared } &&
            ElementAliasLocals.ContainsKey(declared.Local))
        {
            var result = BindRefLocal((ISimpleAssignmentOperation)operation, declared.Local, block, depth, out var place);
            if (result.Classification.IsExact)
            { (_boundAliases ??= [])[core.Second!] = place; }
            return result;
        }

        if (core is { Kind: CoreKind.Store or CoreKind.Update, First: IFieldReferenceOperation } &&
            TryLowerStructFieldRefMutation(operation, block, depth) is { } structMutated)
        { return structMutated; }

        var isRead = core.Kind == CoreKind.Slot;
        var refLocal = isRead ? RefLocalOf(operation)
            : core.Kind is CoreKind.Store or CoreKind.Update ? RefLocalOf(core.First!) : null;
        if (refLocal == null || !ElementAliasLocals.ContainsKey(refLocal.Local))
        { return null; }

        var target = RefTarget(refLocal);
        if (target == null || target is not (ILocalReferenceOperation or IParameterReferenceOperation) && _boundAliases?.ContainsKey(target) != true)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }

        var captured = core.Kind == CoreKind.Update ? core.First as IFlowCaptureReferenceOperation : null;
        return LowerRefLocalUse(operation, target, isRead, block, depth, captured);
    }

    private ILocalReferenceOperation? RefLocalOf(IOperation target)
    {
        return target switch
        {
            ILocalReferenceOperation { Local.RefKind: not RefKind.None } local => local,
            IFlowCaptureReferenceOperation captured => _context.CapturedRefLocal(captured),
            _ => null
        };
    }

    private TotalBodyValue BindRefLocal(ISimpleAssignmentOperation operation, ILocalSymbol declared, IrBlockId block, int depth,
        out Place? place)
    {
        place = null;
        var target = operation.Value;
        if (target is IFieldReferenceOperation projected && !projected.Field.IsStatic &&
            projected.Instance != null && projected.Field.ContainingType.TypeKind == TypeKind.Struct)
        {
            var elementTarget = StructArrayElement(projected, writable: declared.RefKind == RefKind.Ref);
            if (declared.RefKind == RefKind.Ref || elementTarget == null)
            {
                place = AddressOfPlace(operation, projected.Field, projected.Instance, ref block, depth, out var failure);
                if (place is { } projection)
                { return new(ReadRoot(projection), block, FrontendSubsetClassification.Exact); }
                if (failure is { } stopped)
                { return stopped; }
                if (elementTarget == null &&
                    (!CSharpOperationSemantics.IsScalar(projected.Field.Type) ||
                     StructFieldChainRoot(projected, static _ => true) is not IParameterReferenceOperation { Parameter.RefKind: not RefKind.None }))
                { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
            }
            target = (IOperation?)elementTarget ?? projected;
        }
        switch (target)
        {
            case IArrayElementReferenceOperation element:
                {
                    var location = PinArrayElementTarget(element, block);
                    if (!location.Classification.IsExact)
                    { return Approximate(operation, location.Continuation, location.Classification.Abstention); }
                    var address = ElementAccess(element, null, location.Continuation, depth, addressOnly: true,
                        readOnlyAddress: declared.RefKind == RefKind.RefReadOnly);
                    if (operation.Value == element && declared.RefKind == RefKind.Ref && !ApproximateElementReads &&
                        address.Classification.IsExact && address.Value is IrSequenceAccessTerm indexed)
                    { place = new(element, Location: new IrSequenceLocation(indexed.Type, indexed.Sequence, indexed.Index)); }
                    return address;
                }

            case IFieldReferenceOperation field:
                {
                    var current = block;
                    var owner = ImplicitReceiver(field.Instance);
                    if (!field.Field.IsStatic && !IsImplicitThis(field.Instance))
                    {
                        var receiver = PinStoreReceiver(field.Instance!, current);
                        if (!receiver.Classification.IsExact)
                        { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
                        owner = receiver.Value;
                        current = CheckReceiver(field, owner, receiver.Continuation);
                    }
                    if (declared.RefKind == RefKind.Ref && !field.Field.IsStatic && !field.Field.IsReadOnly &&
                        CSharpOperationSemantics.IsMutableModeledStruct(field.Field.Type) &&
                        HasModeledFieldStorageInTargetAssembly(field.Field) && owner != null)
                    { place = new(field, Location: new IrMemberLocation(_context.Type(field.Field.Type), FieldMember(field.Field)!.Value, AsObject(owner), [])); }
                    return new(_factory.Boolean(false), current, FrontendSubsetClassification.Exact);
                }

            case IPropertyReferenceOperation span when IsAdmittedSpanElement(span):
                {
                    var receiver = PinStoreReceiver(span.Instance!, block);
                    if (!receiver.Classification.IsExact)
                    { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
                    var index = PinStoreReceiver(span.Arguments[0].Value, receiver.Continuation);
                    if (!index.Classification.IsExact)
                    { return Approximate(operation, index.Continuation, index.Classification.Abstention); }
                    return LowerSpanElement(span, index.Continuation, depth);
                }

            case IPropertyReferenceOperation current when IsAdmittedSpanEnumeratorCurrent(current):
                return LowerSpanEnumeratorCurrent(current, block, depth, retain: true);

            case IInvocationOperation or IPropertyReferenceOperation or ILocalReferenceOperation { Local.RefKind: not RefKind.None }:
                return LowerReferenceAddress(target, block, readOnly: declared.RefKind == RefKind.RefReadOnly, depth + 1);

            case ILocalReferenceOperation or IParameterReferenceOperation:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);

            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow);
        }
    }

    // MemoryMarshal.CreateSpan and Unsafe.AsRef return an argument that they declare scoped,
    // so only an out parameter can be trusted to end with the call.
    private static bool MayRetainReference(IParameterSymbol? parameter)
    {
        return parameter is { RefKind: not RefKind.None } and not { RefKind: RefKind.Out, ScopedKind: ScopedKind.ScopedRef };
    }

    // A reference can outlive its call in a writable reference result, or in a stack-only value
    // that the call produces or writes. A later write through that value changes the same storage, so the
    // slot must be forgotten at every later write. Only whole locals and parameters have such a slot:
    // opaque writes already invalidate heap places and struct fields.
    internal void MarkRetainedReferences(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments, bool referenceResult)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        if (!referenceResult && !TotalSourceCallSession.MayBeRefLike(method.ReturnType) &&
            (method.IsStatic || method.IsReadOnly || !TotalSourceCallSession.MayBeRefLike(method.ContainingType)) &&
            !method.Parameters.Any(static parameter => parameter.RefKind is RefKind.Ref or RefKind.Out &&
                TotalSourceCallSession.MayBeRefLike(parameter.Type)))
        { return; }
        foreach (var argument in arguments)
        {
            if (!MayRetainReference(argument.Parameter))
            { continue; }
            ISymbol? symbol = UnwrapFrameworkRefArgument(argument.Value) switch
            {
                ILocalReferenceOperation local => local.Local,
                IParameterReferenceOperation owned => owned.Parameter,
                _ => null
            };
            if (symbol != null)
            { _context.MarkEscapedAddress(symbol); }
        }
    }

    private TotalBodyValue LowerRefLocalUse(IOperation operation, IOperation target, bool isRead, IrBlockId block, int depth,
        IFlowCaptureReferenceOperation? captured)
    {
        var original = captured == null ? null : _context.CapturedPlace(captured).Original;
        if (captured != null && original == null)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedMutation); }
        if (_boundAliases?.TryGetValue(target, out var bound) == true && bound is { } address)
        {
            if (!isRead)
            { return MutatePlace(operation, address, block, depth, original); }
            var read = ReadPlace(operation, address, block);
            if (address.Fields == null && _context.NeedsManagedValueLocation(operation))
            { _context.RecordManagedValueLocation(operation, read); }
            return Capture(operation, new(read, block, FrontendSubsetClassification.Exact));
        }
        switch (target)
        {
            case IArrayElementReferenceOperation access:
                return ElementAccess(access, isRead ? null : operation, block, depth, alreadyChecked: true, original: original);

            case IFieldReferenceOperation field:
                if (StructArrayElement(field) is { } element)
                {
                    if (isRead)
                    { return UnknownStructValue(operation, block); }
                    return LowerStructFieldRefMutation(operation, null, element, block, depth);
                }
                if (isRead)
                { return FieldRead(operation, field.Field, field.Instance, block, depth); }
                if (operation is ISimpleAssignmentOperation fieldStore)
                {
                    if (!CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field.Field), _context.Target.ContainingAssembly))
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                    return FieldWrite(fieldStore, field.Field, field.Instance, block, depth);
                }
                if (!IsMutableField(field, field.Field))
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                return FieldMutation(operation, field, field.Field, block, depth, original);

            case IPropertyReferenceOperation span when IsAdmittedSpanElement(span) || IsAdmittedSpanEnumeratorCurrent(span):
                {
                    var getter = span.Property.GetMethod!;
                    var pinned = _context.PinnedOperand(span.Arguments.IsEmpty ? span.Instance! : span.Arguments[0].Value);
                    if (pinned == null)
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
                    var retained = span.Arguments.IsEmpty ? pinned : null;
                    var old = original != null ? new TotalBodyValue(original, block, FrontendSubsetClassification.Exact)
                        : !isRead && operation is ISimpleAssignmentOperation ? (TotalBodyValue?)null
                        : EmitOpaqueCall(operation, getter, [pinned], block, null, IrOpaqueCallEffects.Reads);
                    return isRead ? old!.Value
                        : MutateDereference(operation, getter, block, depth, IrOpaqueCallEffects.Writes, old, retained);
                }

            case IInvocationOperation or IPropertyReferenceOperation when ReferenceMember(target) is { Method: var method }:
                {
                    var old = original != null ? new TotalBodyValue(original, block, FrontendSubsetClassification.Exact)
                        : !isRead && operation is ISimpleAssignmentOperation ? (TotalBodyValue?)null
                        : EmitOpaqueCall(operation, method, [], block, null, IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws);
                    return isRead ? old!.Value
                        : MutateDereference(operation, method, block, depth, IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Throws, old);
                }

            case ILocalReferenceOperation or IParameterReferenceOperation:
                {
                    var symbol = target is ILocalReferenceOperation localTarget
                        ? (ISymbol)localTarget.Local
                        : ((IParameterReferenceOperation)target).Parameter;
                    var place = new Place(target, _context.Variable(symbol));
                    if (!isRead)
                    { return MutatePlace(operation, place, block, depth, original); }
                    var read = ReadPlace(operation, place, block);
                    if (_context.NeedsManagedValueLocation(operation))
                    { _context.RecordManagedValueLocation(operation, read); }
                    return Capture(operation, new(read, block, FrontendSubsetClassification.Exact));
                }

            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow);
        }
    }

    private TotalBodyValue? TryLowerStructFieldRefMutation(IOperation operation, IrBlockId block, int depth)
    {
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation field } => field,
            IIncrementOrDecrementOperation { Target: IFieldReferenceOperation field } => field,
            ICompoundAssignmentOperation { Target: IFieldReferenceOperation field } => field,
            _ => null
        };
        if (target == null)
        { return null; }

        var holder = target.Instance;
        while (holder is IFieldReferenceOperation nested)
        {
            Spend?.Invoke();
            holder = nested.Instance;
        }
        if (holder is not ILocalReferenceOperation { Local.RefKind: RefKind.Ref } refRoot ||
            refRoot.Local.Type.IsReferenceType ||
            !ElementAliasLocals.ContainsKey(refRoot.Local))
        { return null; }

        var boundTarget = RefTarget(refRoot);
        if (boundTarget is ILocalReferenceOperation or IParameterReferenceOperation)
        { return null; }

        if (boundTarget == null || _boundAliases?.TryGetValue(boundTarget, out var bound) != true)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        if (bound != null)
        { return null; }

        if (boundTarget is IFieldReferenceOperation reference && StructArrayElement(reference) is { } element)
        { boundTarget = element; }
        return LowerStructFieldRefMutation(operation, target, boundTarget, block, depth);
    }

    private TotalBodyValue LowerStructFieldRefMutation(IOperation operation, IFieldReferenceOperation? target,
        IOperation boundTarget, IrBlockId block, int depth)
    {
        TotalBodyValue result;
        TotalBodyValue stored;
        if (operation is ISimpleAssignmentOperation simple)
        {
            stored = LowerBodyValue(simple.Value, block, depth + 1);
            if (!stored.Classification.IsExact)
            { return Approximate(operation, stored.Continuation, stored.Classification.Abstention); }
            result = stored;
        }
        else
        {
            var old = target == null ? UnknownStructValue(operation, block) : LowerBodyValue(target, block, depth + 1);
            if (!old.Classification.IsExact)
            { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
            stored = UpdateValue(operation, old.Value, old.Continuation, depth);
            if (!stored.Classification.IsExact)
            { return stored; }
            result = MutationResult(operation, old.Value, stored.Value, stored.Continuation);
        }

        var continuation = stored.Continuation;
        var site = _context.Site(operation);
        switch (boundTarget)
        {
            case IArrayElementReferenceOperation access:
                {
                    var pinnedArray = _context.PinnedOperand(access.ArrayReference);
                    if (pinnedArray == null)
                    { return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow); }
                    ElementWrite(continuation, ElementWriteSite(operation, access), pinnedArray);
                    return new(result.Value, continuation, FrontendSubsetClassification.Exact);
                }

            case IFieldReferenceOperation field:
                {
                    var changed = _context.Temporary(_context.Type(field.Field.Type));
                    _builder!.Havoc(continuation, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, changed);
                    if (field.Field.IsStatic)
                    {
                        _builder.Write(continuation, site, IrWriteRegion.Static);
                    }
                    else
                    {
                        IrTerm receiver;
                        if (IsImplicitThis(field.Instance))
                        {
                            if (ImplicitReceiver(field.Instance) is not { } selfReceiver)
                            { return Approximate(operation, continuation, FrontendAbstention.UnsupportedOperationKind); }
                            receiver = selfReceiver;
                        }
                        else
                        {
                            var pinned = _context.PinnedOperand(field.Instance!);
                            if (pinned == null)
                            { return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow); }
                            receiver = pinned;
                            continuation = ApplyRule(operation, CSharpOperationSemantics.FieldWrite(_factory, receiver, receiver), continuation).Continuation;
                        }
                        Store(continuation, ReceiverWriteSite(operation, field.Instance), FieldStoreWriteRegion(field.Field, field.Instance),
                            field.Field, receiver, _factory.Variable(changed));
                    }
                    return new(result.Value, continuation, FrontendSubsetClassification.Exact);
                }

            case IPropertyReferenceOperation span when IsAdmittedSpanElement(span) || IsAdmittedSpanEnumeratorCurrent(span):
                {
                    var retained = span.Arguments.IsEmpty ? _context.PinnedOperand(span.Instance!) : null;
                    if (span.Arguments.IsEmpty && retained == null)
                    { return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow); }
                    var written = EmitOpaqueCall(operation, span.Property.GetMethod!, retained == null ? [stored.Value] : [retained, stored.Value],
                        continuation, null, IrOpaqueCallEffects.Writes).Continuation;
                    return new(result.Value, written, FrontendSubsetClassification.Exact);
                }

            case IInvocationOperation or IPropertyReferenceOperation when ReferenceMember(boundTarget) is { Method: var method }:
                {
                    var written = EmitOpaqueCall(operation, method, [stored.Value], continuation, null,
                        IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Throws).Continuation;
                    return new(result.Value, written, FrontendSubsetClassification.Exact);
                }

            default:
                return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow);
        }
    }
}
