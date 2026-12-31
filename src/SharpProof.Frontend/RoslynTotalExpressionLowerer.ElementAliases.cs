namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal sealed class RefLocalBinding(IOperation initial, Dictionary<ILocalReferenceOperation, IOperation>? targets = null)
    {
        internal IOperation? TargetOf(ILocalReferenceOperation reference)
        {
            if (targets == null)
            { return initial; }
            return targets.TryGetValue(reference, out var target) ? target : null;
        }
    }

    private readonly record struct RefLocalAccess(BasicBlock Block, ILocalReferenceOperation Reference, IOperation? Binding);

    internal ImmutableDictionary<ILocalSymbol, RefLocalBinding> ElementAliasLocals { get; init; } =
        ImmutableDictionary<ILocalSymbol, RefLocalBinding>.Empty.WithComparers(SymbolEqualityComparer.Default);
    private HashSet<IOperation>? _boundAliases;

    private ISymbol? AliasedLocalStorage(ILocalReferenceOperation local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        if (local.Local.RefKind != RefKind.Ref || !ElementAliasLocals.TryGetValue(local.Local, out var binding))
        { return null; }
        return binding.TargetOf(local) switch
        {
            ILocalReferenceOperation localTarget => localTarget.Local,
            IParameterReferenceOperation parameterTarget => parameterTarget.Parameter,
            _ => null
        };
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

        var compilation = context.Compilation ?? graph.OriginalOperation.SemanticModel?.Compilation;
        var ownerCaptured = context.OwnerCapturedStorage(spend);
        var hasUnknownCaptures = ownerCaptured.IsDefault;
        var capturedSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (!ownerCaptured.IsDefault)
        {
            foreach (var captured in ownerCaptured)
            { capturedSymbols.Add(captured); }
        }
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
                uses.Any(access => access.Binding is IFieldReferenceOperation field && !WritableField(field))))
            { continue; }
            if (PlanRefLocal(uses, spend) is { } binding)
            { bound.Add(local, binding); }
        }
        return bound.ToImmutable();

        bool WritableField(IFieldReferenceOperation reference)
        {
            var field = reference.Field;
            return !field.IsReadOnly &&
                (CSharpOperationSemantics.IsSupportedFieldWrite(field, owner.ContainingAssembly, simpleAssignment: true) ||
                    field.ContainingType.IsReferenceType && CSharpOperationSemantics.HasIndependentFieldStorage(field) &&
                    field.Type.TypeKind == TypeKind.Struct ||
                    StructArrayElement(reference, writable: true) != null);
        }

        void CollectGraphFacts(IOperation root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                spend();
                if (node is IFlowCaptureOperation capture)
                {
                    captureCounts[capture.Id] = captureCounts.TryGetValue(capture.Id, out var count) ? count + 1 : 1;
                }
                else if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    foreach (var inner in node.Descendants())
                    {
                        spend();
                        if (inner is ILocalReferenceOperation innerLocal &&
                            SymbolEqualityComparer.Default.Equals(innerLocal.Local.ContainingSymbol, owner))
                        { capturedSymbols.Add(innerLocal.Local); }
                        else if (inner is IParameterReferenceOperation innerParam &&
                            SymbolEqualityComparer.Default.Equals(innerParam.Parameter.ContainingSymbol, owner))
                        { capturedSymbols.Add(innerParam.Parameter); }
                    }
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
                if (use.Parent is ISimpleAssignmentOperation { IsRef: true } binding && binding.Target == use)
                {
                    if (binding.Parent is not (null or IExpressionStatementOperation { Parent: null }) ||
                        !IsSupportedRefTarget(binding.Value, use.Local, context, compilation, capturedSymbols, hasUnknownCaptures))
                    { refused.Add(use.Local); }
                    else
                    { assignment = new(block, use, binding.Value); }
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
        var initial = uses.FirstOrDefault(static access => access.Binding != null).Binding;
        if (initial == null)
        { return null; }
        if (uses.Count(static access => access.Binding != null) == 1)
        { return new(initial); }

        // A failed address evaluation leaves the previous binding in place. A
        // handler can observe it without a normal edge from the assigning block.
        var region = EnclosingRegion(uses[0].Block);
        var exits = new Dictionary<BasicBlock, IOperation>();
        foreach (var access in uses)
        {
            spend();
            if (EnclosingRegion(access.Block) != region)
            { return null; }
            if (access.Binding is { } target)
            { exits[access.Block] = target; }
        }

        var targets = new Dictionary<ILocalReferenceOperation, IOperation>();
        BasicBlock? current = null;
        IOperation? active = null;
        foreach (var access in uses)
        {
            if (access.Block != current)
            {
                current = access.Block;
                active = null;
            }
            if (access.Binding is { } target)
            { active = target; }
            else
            {
                active ??= ReachingBinding(access.Block, exits, spend);
                if (active == null)
                { return null; }
                targets.Add(access.Reference, active);
            }
        }
        return new(initial, targets);

        static ControlFlowRegion EnclosingRegion(BasicBlock block)
        {
            var region = block.EnclosingRegion;
            while (region.Kind == ControlFlowRegionKind.LocalLifetime && region.EnclosingRegion is { } parent)
            { region = parent; }
            return region;
        }
    }

    private static IOperation? ReachingBinding(BasicBlock block, Dictionary<BasicBlock, IOperation> exits, Action spend)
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
            foreach (var predecessor in current.Predecessors)
            {
                spend();
                if (exits.TryGetValue(predecessor.Source, out var target))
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
        Compilation? compilation, HashSet<ISymbol> capturedSymbols, bool hasUnknownCaptures)
    {
        var type = local.Type;
        var validType = CSharpOperationSemantics.IsValueDomainOrDynamic(type) ||
            CSharpOperationSemantics.IsNestedVector(type) ||
            CSharpOperationSemantics.IsMixedArrayType(type);
        if (!validType)
        { return false; }

        switch (value)
        {
            case IArrayElementReferenceOperation access:
                return access.ArrayReference.Type is IArrayTypeSymbol array &&
                    CSharpOperationSemantics.IsModeledElementAccess(access) &&
                    SymbolEqualityComparer.Default.Equals(array.ElementType, type);

            case IFieldReferenceOperation field:
                if (field.Field.RefKind != RefKind.None || field.Field.IsConst || field.Field.IsVolatile ||
                    field.Field.IsFixedSizeBuffer || !CSharpOperationSemantics.HasIndependentFieldStorage(field.Field) ||
                    !SymbolEqualityComparer.Default.Equals(field.Field.Type, type))
                { return false; }
                if (field.Field.IsStatic)
                { return CSharpOperationSemantics.IsSupportedFieldRead(field.Field); }
                return field.Instance != null && field.Field.ContainingType.IsReferenceType ||
                    StructArrayElement(field, writable: local.RefKind == RefKind.Ref) != null;

            case IPropertyReferenceOperation span when IsSpanIndexerRef(span, compilation):
                return SymbolEqualityComparer.Default.Equals(span.Type, type) &&
                    CSharpOperationSemantics.IsValueDomain(type);

            case IPropertyReferenceOperation current when IsSpanEnumeratorCurrent(current, compilation):
                return SymbolEqualityComparer.Default.Equals(current.Type, type) &&
                    (current.Property.ReturnsByRef || local.RefKind == RefKind.RefReadOnly);

            case IInvocationOperation call when IsOpaqueRefReturnMethod(call.TargetMethod, type):
                return true;

            case IPropertyReferenceOperation prop when prop.Property.GetMethod is { } getter &&
                IsOpaqueRefReturnMethod(getter, type):
                return true;

            case ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsConst: false, IsFixed: false, IsForEach: false, IsUsing: false } targetLocal }:
                return !hasUnknownCaptures &&
                    SymbolEqualityComparer.Default.Equals(targetLocal.ContainingSymbol, context.Target) &&
                    SymbolEqualityComparer.Default.Equals(targetLocal.Type, type) &&
                    !capturedSymbols.Contains(targetLocal);

            case IParameterReferenceOperation { Parameter: { IsThis: false } targetParam }:
                if (hasUnknownCaptures || !context.OwnsParameter(targetParam) ||
                    !SymbolEqualityComparer.Default.Equals(targetParam.Type, type) ||
                    capturedSymbols.Contains(targetParam))
                { return false; }
                return targetParam.RefKind == RefKind.None ||
                    (CSharpOperationSemantics.IsScalar(targetParam.Type) || targetParam.Type.IsReferenceType ||
                        CSharpOperationSemantics.IsPointerType(targetParam.Type)) &&
                    (context.IsWritableRootReference(targetParam) ||
                        local.RefKind == RefKind.RefReadOnly && targetParam.RefKind.IsReadOnlyParameter());

            default:
                return false;
        }
    }

    private static bool IsSpanIndexerRef(IPropertyReferenceOperation property, Compilation? compilation)
    {
        return property is
        {
            Instance: not null, Arguments.Length: 1,
            Property: { IsIndexer: true, IsStatic: false, Parameters.Length: 1, GetMethod: not null }
        } && property.Property.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
            (CSharpOperationSemantics.IsBoundFrameworkType(property.Property.ContainingType, "System.Span`1", compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(property.Property.ContainingType, "System.ReadOnlySpan`1", compilation));
    }

    private static bool IsOpaqueRefReturnMethod(IMethodSymbol method, ITypeSymbol expectedType)
    {
        if (!method.ReturnsByRef && !method.ReturnsByRefReadonly ||
            IsSharpProofApi(method.ContainingNamespace) ||
            !SymbolEqualityComparer.Default.Equals(method.ReturnType, expectedType) ||
            !CSharpOperationSemantics.IsValueDomainOrDynamic(expectedType))
        { return false; }
        var dispatched = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        return method.DeclaringSyntaxReferences.IsEmpty || dispatched;
    }

    private static IArrayElementReferenceOperation? StructArrayElement(IFieldReferenceOperation field, bool writable = false)
    {
        IOperation? current = field;
        while (current is IFieldReferenceOperation access)
        {
            if (access.Field is not { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false,
                    RefKind: RefKind.None, ContainingType.TypeKind: TypeKind.Struct } member ||
                writable && member.IsReadOnly || !CSharpOperationSemantics.HasIndependentFieldStorage(member))
            { return null; }
            current = access.Instance;
        }
        return current is IArrayElementReferenceOperation { Type.TypeKind: TypeKind.Struct } element &&
            CSharpOperationSemantics.IsModeledElementAccess(element) ? element : null;
    }

    private static bool IsSupportedRefUse(ILocalReferenceOperation use, TotalLoweringContext context,
        Dictionary<CaptureId, int> captureCounts, out bool writes)
    {
        writes = false;
        var parent = use.Parent;
        if (parent is IParenthesizedOperation parenthesized)
        { parent = parenthesized.Parent; }

        switch (parent)
        {
            case null:
            case IReturnOperation:
            case IThrowOperation:
            case IAwaitOperation:
            case IBinaryOperation:
            case IUnaryOperation:
            case IConversionOperation:
            case IArrayElementReferenceOperation:
            case ICoalesceOperation:
            case IIsNullOperation:
            case IIsTypeOperation:
            case IIsPatternOperation:
            case ISwitchExpressionOperation:
            case ISwitchExpressionArmOperation:
            case IInterpolationOperation:
            case IInterpolatedStringOperation:
            case ITupleOperation:
            case IArrayInitializerOperation:
            case ICollectionExpressionOperation:
            case IAnonymousObjectCreationOperation:
            case IObjectCreationOperation:
                return true;

            case IConditionalOperation conditional:
                return !conditional.IsRef || conditional.Condition == use;

            case IArgumentOperation argument:
                return argument.Parameter?.RefKind == RefKind.None;

            case ISimpleAssignmentOperation assignment:
                if (assignment.IsRef)
                { return false; }
                writes = assignment.Target == use;
                return !writes || use.Local.RefKind == RefKind.Ref;

            case ICompoundAssignmentOperation compound:
                writes = compound.Target == use;
                return !writes || use.Local.RefKind == RefKind.Ref;

            case IIncrementOrDecrementOperation increment:
                writes = increment.Target == use;
                return !writes || use.Local.RefKind == RefKind.Ref;

            case IFlowCaptureOperation capture when capture.Value == use:
                if (!context.IsStoreTargetCapture(capture.Id))
                { return true; }
                writes = true;
                return use.Local.RefKind == RefKind.Ref &&
                    captureCounts.TryGetValue(capture.Id, out var count) && count == 1;

            case IFieldReferenceOperation field when field.Instance == use:
                if (use.Local.Type.IsReferenceType)
                { return true; }
                return IsSupportedStructFieldRefUse(use, field, out writes);

            case IPropertyReferenceOperation property when property.Instance == use:
                if (use.Local.Type.IsReferenceType)
                { return true; }
                return (property.Property.GetMethod?.IsReadOnly == true || use.Local.Type.IsReadOnly ||
                        CSharpOperationSemantics.IsScalar(use.Local.Type)) &&
                    !IsMutatingParent(property);

            case IInvocationOperation invocation when invocation.Instance == use:
                if (use.Local.Type.IsReferenceType)
                { return true; }
                return invocation.TargetMethod.IsReadOnly || use.Local.Type.IsReadOnly ||
                    CSharpOperationSemantics.IsScalar(use.Local.Type);

            default:
                return false;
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

        if (operation is ISimpleAssignmentOperation
            {
                IsRef: true, Target: ILocalReferenceOperation declared
            } binding && ElementAliasLocals.ContainsKey(declared.Local))
        {
            var result = BindRefLocal(binding, declared.Local, block, depth);
            if (result.Classification.IsExact)
            { (_boundAliases ??= []).Add(binding.Value); }
            return result;
        }

        if (operation is ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation } or
                IIncrementOrDecrementOperation { Target: IFieldReferenceOperation } or
                ICompoundAssignmentOperation { Target: IFieldReferenceOperation } &&
            TryLowerStructFieldRefMutation(operation, block, depth) is { } structMutated)
        {
            return structMutated;
        }

        var isRead = false;
        ILocalReferenceOperation? refLocal = null;
        switch (operation)
        {
            case ILocalReferenceOperation read when read.Local.RefKind != RefKind.None:
                refLocal = read;
                isRead = true;
                break;
            case IFlowCaptureReferenceOperation captured when _context.CapturedRefLocal(captured) is { } capturedLocal:
                refLocal = capturedLocal;
                isRead = true;
                break;
            case ISimpleAssignmentOperation { IsRef: false } simple:
                refLocal = RefLocalOf(simple.Target);
                break;
            case ICompoundAssignmentOperation compound:
                refLocal = RefLocalOf(compound.Target);
                break;
            case IIncrementOrDecrementOperation increment:
                refLocal = RefLocalOf(increment.Target);
                break;
        }
        if (refLocal == null || !ElementAliasLocals.TryGetValue(refLocal.Local, out var alias))
        { return null; }

        var target = alias.TargetOf(refLocal);
        if (target == null || target is not (ILocalReferenceOperation or IParameterReferenceOperation) && _boundAliases?.Contains(target) != true)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }

        return LowerRefLocalUse(operation, target, isRead, block, depth);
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

    private TotalBodyValue BindRefLocal(ISimpleAssignmentOperation operation, ILocalSymbol declared, IrBlockId block, int depth)
    {
        // Store the array location, not a copy of the struct containing the field.
        var target = operation.Value is IFieldReferenceOperation fieldTarget && StructArrayElement(fieldTarget) is { } elementTarget
            ? elementTarget : operation.Value;
        switch (target)
        {
            case IArrayElementReferenceOperation element:
                {
                    var location = PinArrayElementTarget(element, block);
                    if (!location.Classification.IsExact)
                    { return Approximate(operation, location.Continuation, location.Classification.Abstention); }
                    return ElementAccess(element, null, location.Continuation, depth, addressOnly: true,
                        readOnlyAddress: declared.RefKind == RefKind.RefReadOnly);
                }

            case IFieldReferenceOperation field:
                {
                    var current = block;
                    if (!field.Field.IsStatic && !IsImplicitThis(field.Instance))
                    {
                        var receiver = PinStoreReceiver(field.Instance!, current);
                        if (!receiver.Classification.IsExact)
                        { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
                        current = CheckReceiver(field, receiver.Value, receiver.Continuation);
                    }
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

            case IInvocationOperation call:
                return BindOpaqueRefCall(operation, call, call.TargetMethod, call.Instance, call.Arguments, block, depth);

            case IPropertyReferenceOperation prop when prop.Property.GetMethod is { } getter:
                return BindOpaqueRefCall(operation, prop, getter, prop.Instance, prop.Arguments, block, depth);

            case ILocalReferenceOperation or IParameterReferenceOperation:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);

            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow);
        }
    }

    private TotalBodyValue BindOpaqueRefCall(IOperation operation, IOperation target,
        IMethodSymbol method, IOperation? instance, ImmutableArray<IArgumentOperation> arguments, IrBlockId block, int depth)
    {
        ImmutableArray<(int Ordinal, IrVarId? Local)> validated = default;
        if (method.Parameters.Any(static parameter => parameter.RefKind is RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter))
        {
            if (OutArgumentStorage?.Invoke(arguments) is not { } storage)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            validated = storage;
        }
        var called = OpaqueCall(target, method, instance, arguments, block, depth,
            validatedReferences: validated, allowReferenceReturn: true);
        if (called == null)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        if (!called.Value.Classification.IsExact)
        { return Approximate(operation, called.Value.Continuation, called.Value.Classification.Abstention); }
        return new(_factory.Boolean(false), called.Value.Continuation, FrontendSubsetClassification.Exact);
    }

    // An unscoped reference can outlive its call in a writable reference result, or in a stack-only value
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
            if (argument.Parameter is not { RefKind: not RefKind.None, ScopedKind: not ScopedKind.ScopedRef })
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

    private TotalBodyValue LowerRefLocalUse(IOperation operation, IOperation target, bool isRead, IrBlockId block, int depth)
    {
        switch (target)
        {
            case IArrayElementReferenceOperation access:
                return ElementAccess(access, isRead ? null : operation, block, depth, alreadyChecked: true);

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
                    if (!CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field.Field), _context.Target.ContainingAssembly, simpleAssignment: true))
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                    return FieldWrite(fieldStore, field.Field, field.Instance, block, depth);
                }
                if (!IsMutableField(field, allowUnknownInitializer: true))
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                return FieldMutation(operation, field, block, depth);

            case IPropertyReferenceOperation span when IsAdmittedSpanElement(span) || IsAdmittedSpanEnumeratorCurrent(span):
                {
                    var getter = span.Property.GetMethod!;
                    var pinned = _context.PinnedOperand(span.Arguments.IsEmpty ? span.Instance! : span.Arguments[0].Value);
                    if (pinned == null)
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
                    var retained = span.Arguments.IsEmpty ? pinned : null;
                    if (isRead)
                    { return EmitOpaqueCall(operation, getter, [pinned], block, null, IrOpaqueCallEffects.Reads); }
                    if (operation is ISimpleAssignmentOperation spanStore)
                    { return SpanElementWrite(spanStore, getter, spanStore.Value, block, depth, retained); }
                    var old = EmitOpaqueCall(operation, getter, [pinned], block, null, IrOpaqueCallEffects.Reads);
                    return SpanElementUpdate(operation, getter, old, depth, retained);
                }

            case IInvocationOperation or IPropertyReferenceOperation:
                {
                    var method = target is IInvocationOperation inv
                        ? inv.TargetMethod
                        : ((IPropertyReferenceOperation)target).Property.GetMethod!;
                    if (isRead)
                    { return EmitOpaqueCall(operation, method, [], block, null, IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws); }
                    if (operation is ISimpleAssignmentOperation refStore)
                    {
                        var stored = LowerBodyValue(refStore.Value, block, depth + 1);
                        if (!stored.Classification.IsExact)
                        { return Approximate(operation, stored.Continuation, stored.Classification.Abstention); }
                        var written = EmitOpaqueCall(operation, method, [stored.Value], stored.Continuation, null,
                            IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Throws);
                        return new(stored.Value, written.Continuation, FrontendSubsetClassification.Exact);
                    }
                    var old = EmitOpaqueCall(operation, method, [], block, null, IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws);
                    return RefCallUpdate(operation, method, old, depth);
                }

            case ILocalReferenceOperation or IParameterReferenceOperation:
                {
                    var symbol = target is ILocalReferenceOperation localTarget
                        ? (ISymbol)localTarget.Local
                        : ((IParameterReferenceOperation)target).Parameter;
                    var variable = _context.Variable(symbol);
                    if (isRead)
                    { return Capture(operation, new(_factory.Variable(variable), block, FrontendSubsetClassification.Exact)); }
                    if (operation is ISimpleAssignmentOperation localStore)
                    {
                        var right = _context.ConcreteArray(target) != null
                            ? LowerReceiverValue(localStore.Value, block, depth + 1)
                            : LowerBodyValue(localStore.Value, block, depth + 1);
                        if (right.Classification.IsExact)
                        { StoreLocal(operation, target, variable, right); }
                        return right;
                    }
                    if (operation is IIncrementOrDecrementOperation increment)
                    { return Increment(increment, variable, block); }
                    return Compound((ICompoundAssignmentOperation)operation, variable, block, depth);
                }

            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow);
        }
    }

    private TotalBodyValue RefCallUpdate(IOperation operation, IMethodSymbol method, TotalBodyValue old, int depth)
    {
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        TotalBodyValue next;
        if (operation is IIncrementOrDecrementOperation increment)
        { next = ApplyClassifiedRule(operation, IncrementRule(increment, old.Value, old.Continuation), old.Continuation); }
        else
        {
            var compound = (ICompoundAssignmentOperation)operation;
            var right = LowerBodyValue(compound.Value, old.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            next = ApplyClassifiedRule(operation, CompoundRule(compound, old.Value, right.Value, right.Continuation), right.Continuation);
        }
        if (!next.Classification.IsExact)
        { return next; }
        var written = EmitOpaqueCall(operation, method, [next.Value], next.Continuation, null,
            IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Throws).Continuation;
        return new(operation is IIncrementOrDecrementOperation { IsPostfix: true } ? old.Value : next.Value, written,
            FrontendSubsetClassification.Exact);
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
            !ElementAliasLocals.TryGetValue(refRoot.Local, out var alias))
        { return null; }

        var boundTarget = alias.TargetOf(refRoot);
        if (boundTarget is ILocalReferenceOperation or IParameterReferenceOperation)
        { return null; }

        if (boundTarget == null || _boundAliases?.Contains(boundTarget) != true)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }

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
            if (operation is IIncrementOrDecrementOperation increment)
            { stored = ApplyClassifiedRule(operation, IncrementRule(increment, old.Value, old.Continuation), old.Continuation); }
            else
            {
                var compound = (ICompoundAssignmentOperation)operation;
                var right = LowerBodyValue(compound.Value, old.Continuation, depth + 1);
                if (!right.Classification.IsExact)
                { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
                stored = ApplyClassifiedRule(operation, CompoundRule(compound, old.Value, right.Value, right.Continuation), right.Continuation);
            }
            if (!stored.Classification.IsExact)
            { return stored; }
            result = operation is IIncrementOrDecrementOperation { IsPostfix: true }
                ? new(old.Value, stored.Continuation, FrontendSubsetClassification.Exact)
                : stored;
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
                    var writeSite = access.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax element &&
                        CSharpOperationSemantics.IsFreshReceiver(element.Expression, _context.Compilation)
                        ? _context.FreshWriteSite(operation) : site;
                    ElementWrite(continuation, writeSite, pinnedArray);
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
                        var region = field.Instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
                        Store(continuation, ReceiverWriteSite(operation, field.Instance), region, field.Field, receiver, _factory.Variable(changed));
                    }
                    return new(result.Value, continuation, FrontendSubsetClassification.Exact);
                }

            case IPropertyReferenceOperation span when IsAdmittedSpanElement(span) || IsAdmittedSpanEnumeratorCurrent(span):
                {
                    var retained = span.Arguments.IsEmpty ? _context.PinnedOperand(span.Instance!) : null;
                    if (span.Arguments.IsEmpty && retained == null)
                    { return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow); }
                    var written = WriteSpanElement(operation, span.Property.GetMethod!, stored.Value, continuation, retained);
                    return new(result.Value, written, FrontendSubsetClassification.Exact);
                }

            case IInvocationOperation or IPropertyReferenceOperation:
                {
                    var method = boundTarget is IInvocationOperation inv
                        ? inv.TargetMethod
                        : ((IPropertyReferenceOperation)boundTarget).Property.GetMethod!;
                    var written = EmitOpaqueCall(operation, method, [stored.Value], continuation, null,
                        IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Throws).Continuation;
                    return new(result.Value, written, FrontendSubsetClassification.Exact);
                }

            default:
                return Approximate(operation, continuation, FrontendAbstention.UnsupportedControlFlow);
        }
    }
}
