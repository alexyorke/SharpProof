namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal bool TryStructStorage(IOperation? instance, out IrVarId storage)
    {
        storage = default;
        if (instance == null)
        { return false; }
        if (IsImplicitThis(instance))
        {
            if (!_context.MutatesOwnReceiver || _context.Receiver is not { } self)
            { return false; }
            storage = self.Current;
            return true;
        }
        if (IsStructWithClone(instance))
        {
            storage = _context.Capture(((IFlowCaptureReferenceOperation)instance).Id, instance.Type);
            return true;
        }
        var symbol = instance switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.Ref } refLocal => AliasedLocalStorage(refLocal),
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFlowCaptureReferenceOperation capture => _context.StorageCaptureSymbol(capture.Id),
            _ => (ISymbol?)null
        };
        var owned = symbol switch
        {
            ILocalSymbol { RefKind: RefKind.None, IsConst: false, IsForEach: false, IsUsing: false, IsFixed: false } local =>
                SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, _context.Target),
            IParameterSymbol { RefKind: RefKind.None, IsThis: false } parameter => _context.OwnsParameter(parameter),
            _ => false
        };
        if (!owned || RootClosure != null && RootClosure.Captures.Contains(symbol!, SymbolEqualityComparer.Default))
        { return false; }
        storage = _context.Variable(symbol!);
        return true;
    }

    // The operand of a struct with-expression is captured by value: member
    // stores change that copy, never the variable it was copied from.
    private static bool IsStructWithClone(IOperation instance)
    {
        if (instance is not IFlowCaptureReferenceOperation { Type.IsValueType: true })
        { return false; }
        var operand = instance.Syntax;
        while (operand.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { operand = parenthesized; }
        return operand.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.WithExpressionSyntax with && with.Expression == operand;
    }

    internal bool IsCopiedStructReceiver(IOperation instance, IMethodSymbol method)
    {
        instance = RepositoryParameterGuard.NotNull(instance, nameof(instance));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (IsImplicitThis(instance))
        { return _context.Target.IsReadOnly && _context.Target.MethodKind != MethodKind.Constructor; }
        return instance is IInvocationOperation { TargetMethod: { ReturnsByRef: false, ReturnsByRefReadonly: false } } or
            IObjectCreationOperation or
            IPropertyReferenceOperation { Property: { ReturnsByRef: false, ReturnsByRefReadonly: false } } or
            ILocalReferenceOperation { Local: { RefKind: RefKind.None } and ({ IsForEach: true } or { IsUsing: true }) } ||
            !method.IsReadOnly && (instance is IParameterReferenceOperation parameter && parameter.Parameter.RefKind.IsReadOnlyParameter() ||
                instance is IFlowCaptureReferenceOperation capture &&
                _context.StorageCaptureSymbol(capture.Id) is IParameterSymbol captured && captured.RefKind.IsReadOnlyParameter());
    }

    private bool MayMutateStructPlace(IMethodSymbol method, IOperation? instance)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (instance == null || _context.SpecializeSourceType(instance.Type) is not INamedTypeSymbol type || method.IsStatic || method.IsReadOnly ||
            !CSharpOperationSemantics.IsMutableModeledStruct(type) || IsCopiedStructReceiver(instance, method))
        { return false; }
        if (SymbolEqualityComparer.Default.Equals(method.ContainingType, type) || method.ContainingType.TypeKind == TypeKind.Interface)
        { return true; }
        foreach (var candidate in type.GetMembers(method.Name).OfType<IMethodSymbol>())
        {
            Spend?.Invoke();
            for (var overridden = candidate.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
            {
                if (SymbolEqualityComparer.Default.Equals(overridden.OriginalDefinition, method.OriginalDefinition))
                { return !candidate.IsReadOnly; }
            }
        }
        return false;
    }

    // A place keeps its location, so a later load observes writes made by the RHS.
    // Struct projections are ordered from the leaf back toward that location.
    private readonly record struct Place(IOperation Source, IrVarId Slot = default, IrLocation? Location = null,
        List<IFieldSymbol>? Fields = null);
    private Dictionary<CaptureId, Place>? _capturedPlaces;

    private TotalBodyValue? StructMutation(IOperation operation, IrBlockId block, int depth)
    {
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false } assignment => assignment.Target,
            ICompoundAssignmentOperation compound => compound.Target,
            IIncrementOrDecrementOperation increment => increment.Target,
            _ => null
        };
        if (target == null || Reject(operation, depth) != FrontendAbstention.None)
        { return null; }
        if (target is IFlowCaptureReferenceOperation capture && _capturedPlaces?.TryGetValue(capture.Id, out var held) == true)
        {
            var original = operation is ICompoundAssignmentOperation
                ? _factory.Variable(_context.Capture(capture.Id, capture.Type)) : null;
            return MutatePlace(operation, held, block, depth, original);
        }
        var access = target as IMemberReferenceOperation ?? _context.ResolvedCapturedStore(target) as IMemberReferenceOperation;
        var field = StructPlaceField(access);
        var instance = access?.Instance;
        if (operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation &&
            !_context.MutatesOwnReceiver &&
            OwnFieldTarget(access, field, instance, out var ownField, out var ownInstance, out var ownOwner) &&
            IsImplicitThis(ownInstance) && _context.Receiver != null &&
            CSharpOperationSemantics.IsModeledStruct(ownOwner) &&
            (_context.Target.MethodKind == MethodKind.Constructor || !ownField.IsReadOnly && !_context.Target.IsReadOnly))
        {
            if (!CanReplaceStructField(ownOwner))
            { return null; }
            var old = Pin(operation, StructField(operation, ownOwner, ownField, _context.ReceiverValue()!, block), block);
            var next = UpdateValue(operation, old, block, depth);
            if (!next.Classification.IsExact)
            { return next; }
            if (_context.Target.MethodKind == MethodKind.Constructor)
            {
                Store(next.Continuation, ReceiverWriteSite(operation, ownInstance), FieldStoreWriteRegion(ownField, ownInstance),
                    ownField, _context.ReceiverValue(), next.Value);
            }
            else
            { WriteFieldEffect(next.Continuation, ReceiverWriteSite(operation, ownInstance), _context.ReceiverValue()); }
            return MutationResult(operation, old, next.Value, next.Continuation);
        }
        if (field == null || instance == null || _context.Target.MethodKind == MethodKind.Constructor && IsImplicitThis(instance) ||
            operation is ICompoundAssignmentOperation delegated && IsDelegateUpdate(delegated))
        { return null; }
        var place = AddressOfPlace(operation, field, instance, ref block, depth, out var failure);
        return place is { } address ? MutatePlace(operation, address, block, depth) : failure;
    }

    private IFieldSymbol? StructPlaceField(IMemberReferenceOperation? access)
    {
        return access switch
        {
            IFieldReferenceOperation direct when IsWritableStructField(direct) => direct.Field,
            IPropertyReferenceOperation { Arguments.IsEmpty: true } property
                when CSharpOperationSemantics.StructAutoPropertyField(property.Property) is { } backing &&
                    (backing.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) ||
                        SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, backing.ContainingType) ||
                        FieldInitializationFree(property, backing.ContainingType)) => backing,
            _ => null
        };
    }

    internal TotalBodyValue? PinMemberStoreTarget(IFlowCaptureOperation capture, IMemberReferenceOperation target, IrBlockId block)
    {
        var instance = target.Instance!;
        var compound = _context.IsCompoundTargetCapture(capture.Id);
        if (StructPlaceField(target) is { } field)
        {
            var place = AddressOfPlace(capture, field, instance, ref block, 0, out var failure);
            if (place is not { } address)
            { return failure; }
            (_capturedPlaces ??= [])[capture.Id] = address;
            return new(compound ? ReadPlace(target, address, block) : ReadRoot(address), block, FrontendSubsetClassification.Exact);
        }
        if (target is not IFieldReferenceOperation || instance.Type is not { IsReferenceType: true })
        { return null; }
        if (IsImplicitThis(instance))
        { return compound ? LowerBodyValue(target, block, 0) : null; }
        if (instance is IInstanceReferenceOperation)
        { return null; }
        var pinned = PinStoreReceiver(instance, block);
        return compound && pinned.Classification.IsExact ? LowerBodyValue(target, pinned.Continuation, 0) : pinned;
    }

    private TotalBodyValue MutatePlace(IOperation operation, Place place, IrBlockId block, int depth, IrTerm? original = null)
    {
        TotalBodyValue next;
        if (operation is ISimpleAssignmentOperation simple)
        {
            next = place.Fields == null && !place.Slot.IsDefault && _context.ConcreteArray(place.Source) != null
                ? LowerReceiverValue(simple.Value, block, depth + 1)
                : LowerBodyValue(simple.Value, block, depth + 1);
        }
        else
        {
            original ??= Pin(operation, ReadPlace(operation, place, block), block);
            next = UpdateValue(operation, original, block, depth);
        }
        if (!next.Classification.IsExact)
        { return next; }
        WritePlace(operation, place, next.Value, next.Continuation);
        return original == null ? next : MutationResult(operation, original, next.Value, next.Continuation);
    }

    private Place? AddressOfPlace(IOperation operation, IFieldSymbol field, IOperation instance, ref IrBlockId block,
        int depth, out TotalBodyValue? failure)
    {
        failure = null;
        var fields = new List<IFieldSymbol>();
        while (true)
        {
            field = BoundField(field);
            if (fields.Count > 8 || field is not
                { IsStatic: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } ||
                !CSharpOperationSemantics.IsModeledStruct(field.ContainingType) ||
                (field.IsReadOnly || field.ContainingType.IsReadOnly) && !IsStructWithClone(instance) ||
                !SymbolEqualityComparer.Default.Equals(instance.Type, field.ContainingType) ||
                !HasModeledFieldStorageInTargetAssembly(field) || !CanReplaceStructField(field.ContainingType))
            { return null; }
            fields.Add(field);
            if (instance is not IFieldReferenceOperation { Field.ContainingType.TypeKind: TypeKind.Struct, Instance: { } parent } inner)
            { break; }
            Spend?.Invoke();
            field = inner.Field;
            instance = parent;
        }
        if (TryStructStorage(instance, out var storage))
        { return new(instance, storage, Fields: fields); }
        if (instance is ILocalReferenceOperation { Local.RefKind: RefKind.Ref } alias &&
            RefTarget(alias) is { } target && _boundAliases?.TryGetValue(target, out var bound) == true && bound is { } boundPlace)
        {
            if (boundPlace.Fields != null)
            { fields.AddRange(boundPlace.Fields); }
            return boundPlace with { Fields = fields };
        }
        if (instance is IFlowCaptureReferenceOperation capture && operation is ISimpleAssignmentOperation &&
            _context.StorageCaptureSymbol(capture.Id) == null && _context.ResolvedCapturedStore(capture) == null)
        { return new(instance, _context.Capture(capture.Id, instance.Type), Fields: fields); }
        if (instance is IArrayElementReferenceOperation element && !ApproximateElementReads &&
            CSharpOperationSemantics.IsModeledVectorElementAccess(element))
        {
            var address = ElementAccess(element, null, block, depth, addressOnly: true);
            if (!address.Classification.IsExact || address.Value is not IrSequenceAccessTerm indexed)
            {
                failure = Approximate(operation, address.Continuation, FrontendAbstention.UnsupportedOperationKind);
                return null;
            }
            block = address.Continuation;
            return new(element, Location: new IrSequenceLocation(indexed.Type, indexed.Sequence, indexed.Index), Fields: fields);
        }
        if (instance is not IFieldReferenceOperation { Field.ContainingType.IsReferenceType: true, Instance: { } receiver } outer)
        { return null; }
        var root = BoundField(outer.Field);
        if (root is not { IsStatic: false, IsReadOnly: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } ||
            !HasModeledFieldStorageInTargetAssembly(root) ||
            !TryLowerStructPlaceOwner(operation, receiver, block, depth, out var owner, out block, out failure))
        { return null; }
        return new(outer, Location: new IrMemberLocation(_context.Type(root.Type), FieldMember(root)!.Value, AsObject(owner!), []), Fields: fields);
    }

    private IrTerm ReadRoot(Place place)
    {
        return place.Location switch
        {
            null => _factory.Variable(place.Slot),
            IrSequenceLocation element => _factory.SequenceAccess(element.Sequence, element.Index),
            IrMemberLocation field => _factory.PureOpaque(field.Member, field.Receiver),
            _ => throw new InvalidOperationException("The place is not readable.")
        };
    }

    private IrTerm ReadPlace(IOperation operation, Place place, IrBlockId block)
    {
        var value = ReadRoot(place);
        if (place.Fields is not { } fields)
        { return value; }
        for (var index = fields.Count - 1; index >= 0; index--)
        {
            var field = fields[index];
            value = StructField(operation, field.ContainingType, field, value, block);
        }
        return value;
    }

    private void WritePlace(IOperation operation, Place place, IrTerm value, IrBlockId block, OperationId? writeSite = null)
    {
        // Rebuild from the storage at write time. A nested assignment can have
        // changed another member, even when the old leaf value was pinned.
        if (place.Fields is { Count: > 0 } fields)
        {
            var parents = new IrTerm[fields.Count];
            parents[parents.Length - 1] = ReadRoot(place);
            for (var index = parents.Length - 1; index > 0; index--)
            {
                var field = fields[index];
                parents[index - 1] = StructField(operation, field.ContainingType, field, parents[index], block);
            }
            for (var index = 0; index < parents.Length; index++)
            {
                var field = fields[index];
                value = CopyStruct(operation, field.ContainingType, parents[index], block, (field, value));
            }
        }
        switch (place.Location)
        {
            case null:
                StoreLocal(operation, place.Source, place.Slot, new(value, block, FrontendSubsetClassification.Exact));
                break;
            case IrSequenceLocation element:
                _builder!.ElementStore(block, writeSite ?? ElementWriteSite(operation, place.Source), element.Sequence, element.Index,
                    _context.BridgeValue(value, element.Type));
                break;
            case IrMemberLocation { Receiver: { } receiver } member when place.Source is IFieldReferenceOperation field:
                Store(block, ReceiverWriteSite(operation, field.Instance), FieldStoreWriteRegion(field.Field, field.Instance),
                    field.Field, receiver, _context.BridgeValue(value, member.Type));
                break;
            default:
                throw new InvalidOperationException("The place has no writable storage.");
        }
    }

    private static TotalBodyValue MutationResult(IOperation operation, IrTerm old, IrTerm next, IrBlockId written)
    {
        return new(operation is IIncrementOrDecrementOperation { IsPostfix: true } ? old : next,
            written, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? UnmodeledStructConstructorStore(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_context.Target is not { MethodKind: MethodKind.Constructor, IsStatic: false } ||
            _context.Target.ContainingType.TypeKind != TypeKind.Struct ||
            CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType) ||
            Reject(operation, depth) != FrontendAbstention.None)
        { return null; }
        var writeSite = FreshReceiver ? _context.FreshWriteSite(operation) : _context.Site(operation);
        if (operation is ISimpleAssignmentOperation
            {
                IsRef: true, Parent: IExpressionStatementOperation,
                Target: IFieldReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                    Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.Ref or RefKind.RefReadOnly } refField
                },
                Value: IParameterReferenceOperation { Parameter: { ScopedKind: ScopedKind.None } source }
            } binding &&
            _context.Target.ContainingType is { IsRefLikeType: true, IsReadOnly: true } owner &&
            SymbolEqualityComparer.Default.Equals(refField.ContainingType, owner) &&
            SymbolEqualityComparer.Default.Equals(refField.Type, source.Type) &&
            _context.OwnsParameter(source) &&
            (source.RefKind == RefKind.Ref || refField.RefKind == RefKind.RefReadOnly && source.RefKind.IsReadOnlyParameter()))
        {
            // A ref field stores the caller's location. Reading the pointee here
            // would lose aliasing and could dereference a null managed reference.
            var address = LowerReferenceAddress(binding.Value, block, refField.RefKind == RefKind.RefReadOnly, depth + 1);
            if (address.Classification.IsExact)
            { _builder!.Write(address.Continuation, writeSite, IrWriteRegion.Field); }
            return address;
        }
        if (operation is ISimpleAssignmentOperation { IsRef: false } simple)
        {
            if (IsUnmodeledStructThis(simple.Target))
            {
                var right = LowerBodyValue(simple.Value, block, depth + 1);
                if (!right.Classification.IsExact)
                { return right; }
                _builder!.Write(right.Continuation, writeSite, IrWriteRegion.Field);
                return new(right.Value, right.Continuation, FrontendSubsetClassification.Exact);
            }
            if (TryUnmodeledConstructorTarget(simple.Target, out var targetField))
            {
                if (CSharpOperationSemantics.CanLowerOpenStructConstructor(_context.Target) &&
                    _context.Receiver != null &&
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(BoundField(targetField!),
                        (simple.Target as IFieldReferenceOperation)?.Instance ??
                        (simple.Target as IPropertyReferenceOperation)?.Instance,
                        _context.Target, _context.Target.ContainingAssembly))
                { return null; }
                var right = LowerBodyValue(simple.Value, block, depth + 1);
                if (!right.Classification.IsExact)
                { return right; }
                WriteFieldEffect(right.Continuation, writeSite, _context.ReceiverValue());
                return new(right.Value, right.Continuation, FrontendSubsetClassification.Exact);
            }
            return null;
        }
        var target = operation switch
        {
            ICompoundAssignmentOperation compounded => compounded.Target,
            IIncrementOrDecrementOperation incremented => incremented.Target,
            _ => null
        };
        if (target == null || !TryUnmodeledConstructorTarget(target, out var field))
        { return null; }
        var old = HavocTemporary(target, block, _context.Type(field!.Type));
        var next = UpdateValue(operation, old, block, depth);
        if (!next.Classification.IsExact)
        { return next; }
        _builder!.Write(next.Continuation, writeSite, IrWriteRegion.Field);
        return MutationResult(operation, old, next.Value, next.Continuation);

        bool TryUnmodeledConstructorTarget(IOperation candidate, out IFieldSymbol? resolvedField)
        {
            var reference = candidate as IFieldReferenceOperation ?? _context.CapturedField(candidate);
            var property = candidate as IPropertyReferenceOperation ?? _context.CapturedProperty(candidate);
            var holder = reference?.Instance ?? property?.Instance;
            resolvedField = reference?.Field ?? (property is { Arguments.Length: 0 }
                ? CSharpOperationSemantics.UnmodeledStructAutoPropertyField(property.Property) : null);
            if (resolvedField is not { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } ||
                !CSharpOperationSemantics.IsValueDomain(resolvedField.Type))
            { return false; }
            if (IsUnmodeledStructThis(holder))
            { return operation is ISimpleAssignmentOperation || !resolvedField.IsReadOnly; }
            if (reference == null || !IsWritableStructField(reference))
            { return false; }
            while (holder is IFieldReferenceOperation nested && IsWritableStructField(nested))
            {
                Spend?.Invoke();
                holder = nested.Instance;
            }
            return IsUnmodeledStructThis(holder);
        }
    }

    private TotalBodyValue? StructFieldStore(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation is not ISimpleAssignmentOperation { IsRef: false } assignment ||
            (assignment.Target as IFieldReferenceOperation ?? _context.CapturedField(assignment.Target)) is not { } target ||
            !IsWritableStructField(target) || Reject(operation, depth) != FrontendAbstention.None)
        { return null; }
        if (AllowOpaqueCalls && _context.Target is { MethodKind: MethodKind.Ordinary, IsAsync: false, IsReadOnly: false } &&
            target.Field.ContainingType is { IsGenericType: false, IsRefLikeType: false } &&
            target.Field.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false, IsGenericType: false } &&
            SymbolEqualityComparer.Default.Equals(target.Field.ContainingType, _context.Target.ContainingType) &&
            (IsUnmodeledStructThis(target.Instance) || IsImplicitThis(target.Instance) && _context.Receiver != null && !_context.CopiesReceiver) &&
            RootBody?.Invoke() == true && CSharpOperationSemantics.HasIndependentFieldStorage(target.Field))
        {
            // The caller owns this location. A modeled receiver is a value snapshot, so mutating
            // its slots would also change copies. Record the write after evaluating the value.
            var value = LowerBodyValue(assignment.Value, block, depth + 1);
            if (!value.Classification.IsExact)
            { return value; }
            if (assignment.Parent is not IExpressionStatementOperation)
            { value = Pin(assignment.Value, value); }
            WriteFieldEffect(value.Continuation, _context.Site(operation), ImplicitReceiver(target.Instance));
            return value;
        }
        if (assignment.Target != target || !CSharpOperationSemantics.IsUnmodeledStruct(target.Field.ContainingType))
        { return null; }
        if (!TryUnmodeledStructPlace(target.Instance, out var storage, out var held))
        { return null; }
        IrTerm? receiver = null;
        if (held != null && !TryLowerStructPlaceOwner(operation, held.Instance, block, depth, out receiver, out block, out var failure))
        { return failure; }
        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        StoreUnmodeledStructPlace(assignment, storage, held, receiver, right.Continuation);
        return new(right.Value, right.Continuation, FrontendSubsetClassification.Exact);
    }

    private bool TryUnmodeledStructPlace(IOperation? holder, out IrVarId storage, out IFieldReferenceOperation? held)
    {
        while (holder is IFieldReferenceOperation nested && IsFieldOfUnmodeledStruct(nested))
        {
            Spend?.Invoke();
            holder = nested.Instance;
        }
        held = null;
        if (TryStructStorage(holder, out storage))
        { return true; }
        if (holder is not IFieldReferenceOperation
            {
                Instance: not null,
                Field: { IsStatic: false, IsVolatile: false, ContainingType.IsReferenceType: true }
            } field || !CSharpOperationSemantics.HasIndependentFieldStorage(field.Field))
        { return false; }
        held = field;
        return true;
    }

    private void StoreUnmodeledStructPlace(ISimpleAssignmentOperation assignment, IrVarId storage,
        IFieldReferenceOperation? held, IrTerm? receiver, IrBlockId block)
    {
        var changed = HavocTemporary(assignment, block, held == null ? _factory.GetVariableInfo(storage).Type : _context.Type(held.Type));
        if (held == null)
        {
            var assigned = _builder!.Assign(block, _context.Site(assignment), storage, changed);
            _builder.Write(block, assigned.Operation, IrWriteRegion.Local);
        }
        else
        {
            Store(block, ReceiverWriteSite(assignment, held.Instance), FieldStoreWriteRegion(held.Field, held.Instance), held.Field, receiver, changed);
        }
    }

    private bool HasModeledFieldStorageInTargetAssembly(IFieldSymbol field)
    {
        return HasModeledFieldStorage(field) && FieldMember(field) != null &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, _context.Target.ContainingAssembly);
    }

    private bool TryLowerStructPlaceOwner(IOperation operation, IOperation? instance, IrBlockId block, int depth,
        out IrTerm? owner, out IrBlockId current, out TotalBodyValue? failure)
    {
        owner = null;
        current = block;
        failure = null;
        if (instance == null)
        { return false; }
        if (IsImplicitThis(instance))
        {
            if (_context.ReceiverValue() is not { } self)
            { return false; }
            owner = self;
        }
        else
        {
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            {
                failure = Approximate(operation, lowered.Continuation, lowered.Classification.Abstention);
                return false;
            }
            owner = Pin(instance, lowered.Value, lowered.Continuation);
            current = lowered.Continuation;
        }
        if (_factory.GetTypeInfo(owner.Type).Kind != IrTypeKind.Reference)
        { owner = null; return false; }
        current = ApplyGuard(operation, CSharpOperationSemantics.FieldWrite(_factory, owner, owner), current);
        return true;
    }

    private IrTerm CopyStruct(IOperation operation, INamedTypeSymbol type, IrTerm current, IrBlockId block,
        (IFieldSymbol Field, IrTerm Value)? replacement = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var allocated = _context.Type(type);
        _factory.RegisterValueStructType(allocated);
        var bridged = _context.BridgeValue(current, allocated);
        var target = _context.Temporary(allocated);
        _builder!.Allocate(block, _context.StructUpdateSite(operation), allocated, target);
        var created = _factory.Variable(target);
        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
            { continue; }
            Spend?.Invoke();
            var slot = FieldMember(field) ?? throw new InvalidOperationException("A modeled struct field has no slot.");
            IrTerm stored;
            if (replacement is { } update && SymbolEqualityComparer.Default.Equals(field, update.Field))
            { stored = _context.BridgeValue(update.Value, _factory.GetMemberInfo(slot).ReturnType); }
            else
            {
                var copied = _context.Temporary(_factory.GetMemberInfo(slot).ReturnType);
                _builder!.Assign(block, _context.Site(operation), copied, StructField(operation, type, field, bridged, block));
                stored = _factory.Variable(copied);
            }
            RepositoryParameterGuard.ThrowIfInvalid(!StoreInitializer(field, created, operation, stored, block, fresh: true), nameof(type));
        }
        return created;
    }

    private static bool IsFieldOfUnmodeledStruct(IFieldReferenceOperation reference)
    {
        return !reference.Field.ContainingType.IsTupleType && IsWritableStructField(reference) &&
            CSharpOperationSemantics.IsUnmodeledStruct(reference.Field.ContainingType);
    }

    private static bool IsWritableStructField(IFieldReferenceOperation reference)
    {
        return reference is
        {
            Instance: not null,
            Field:
            {
                IsStatic: false, IsReadOnly: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None,
                ContainingType.TypeKind: TypeKind.Struct
            }
        } && (!reference.Field.ContainingType.IsTupleType ||
            CSharpOperationSemantics.IsFrameworkTupleType(reference.Field.ContainingType));
    }

    // Own-field target for the root/ctor receiver branch: the field/backing
    // already extracted by StructMutation, or a direct field reference whose
    // readonly field the copy-path extraction declines (constructor stores).
    private static bool OwnFieldTarget(IOperation? target, IFieldSymbol? field, IOperation? instance,
        out IFieldSymbol ownField, out IOperation? ownInstance, out INamedTypeSymbol owner)
    {
        ownField = field!;
        ownInstance = instance;
        owner = null!;
        if (ownField == null && target is IFieldReferenceOperation { Field.IsStatic: false } fieldTarget)
        {
            ownField = fieldTarget.Field;
            ownInstance = fieldTarget.Instance;
        }
        else if (ownField == null && target is IPropertyReferenceOperation { Arguments.Length: 0 } propertyTarget &&
            CSharpOperationSemantics.GetOnlyAutoPropertyField(propertyTarget.Property) is { } backing)
        {
            ownField = backing;
            ownInstance = propertyTarget.Instance;
        }
        if (ownField?.ContainingType is not INamedTypeSymbol containing || ownInstance == null ||
            !SymbolEqualityComparer.Default.Equals(ownInstance.Type, containing))
        { return false; }
        owner = containing;
        return true;
    }

    private bool CanReplaceStructField(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        var slots = true;
        foreach (var member in type.GetMembers())
        {
            Spend?.Invoke();
            slots &= member is not IFieldSymbol { IsStatic: false, IsConst: false } field || FieldMember(field) != null;
        }
        return slots;
    }

    private IrTerm StructField(IOperation operation, INamedTypeSymbol type, IFieldSymbol field, IrTerm owner, IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var member = FieldMember(field) ?? throw new InvalidOperationException("A modeled struct field has no slot.");
        if (!ApproximateElementReads)
        { return StructGuardedRead(type, member, owner); }
        return HavocTemporary(operation, block, _factory.GetMemberInfo(member).ReturnType);
    }

    private IrTerm HavocTemporary(IOperation operation, IrBlockId block, IrTypeId type)
    {
        var temporary = _context.Temporary(type);
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, temporary);
        return _factory.Variable(temporary);
    }
}
