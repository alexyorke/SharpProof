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

    private TotalBodyValue? StructMutation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false } assigned => assigned.Target,
            ICompoundAssignmentOperation compounded => compounded.Target,
            IIncrementOrDecrementOperation incremented => incremented.Target,
            _ => null
        };
        IFieldSymbol? field = null;
        IOperation? instance = null;
        if (target is IFieldReferenceOperation { Field.IsStatic: false, Field.IsReadOnly: false } fieldTarget)
        {
            field = fieldTarget.Field;
            instance = fieldTarget.Instance;
        }
        else if (target is IPropertyReferenceOperation { Arguments.Length: 0 } propertyTarget &&
            CSharpOperationSemantics.StructAutoPropertyField(propertyTarget.Property) is { } backing &&
            (backing.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) ||
                SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, backing.ContainingType) ||
                FieldInitializationFree(propertyTarget, backing.ContainingType)))
        {
            field = backing;
            instance = propertyTarget.Instance;
        }
        // Root/ctor receiver: increment/compound on an own field of the
        // modeled receiver has no copy storage (MutatesOwnReceiver is false
        // at the root and in constructors), while simple assignments already
        // lower through the field-effect paths. Read the field from the
        // receiver, compute the next value with the shared dispatch, and
        // store it back through the receiver write the simple paths use.
        // Readonly fields are admitted only in constructors, where assigning
        // them is legal; modeled owners have no volatile/fixed fields.
        if (operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation &&
            !_context.MutatesOwnReceiver &&
            OwnFieldTarget(target, field, instance, out var ownField, out var ownInstance, out var ownOwner) &&
            IsImplicitThis(ownInstance) && _context.Receiver != null &&
            CSharpOperationSemantics.IsModeledStruct(ownOwner) &&
            (_context.Target.MethodKind == MethodKind.Constructor ||
                !ownField.IsReadOnly && !_context.Target.IsReadOnly) &&
            Reject(operation, depth) == FrontendAbstention.None)
        {
            if (!CanReplaceStructField(ownOwner))
            { return null; }
            var ownOld = Pin(operation, new TotalBodyValue(StructField(operation, ownOwner, ownField, _context.ReceiverValue()!, block), block,
                FrontendSubsetClassification.Exact));
            var ownNext = StructMutationNextValue(operation, ownOld.Value, ownOld.Continuation, depth, AdmitStringAppend(operation));
            if (!ownNext.Classification.IsExact)
            { return ownNext; }
            if (_context.Target.MethodKind == MethodKind.Constructor)
            {
                Store(ownNext.Continuation, ReceiverWriteSite(operation, ownInstance), StructPlaceWriteRegion(ownInstance), ownField,
                    _context.ReceiverValue(), ownNext.Value);
            }
            else
            {
                WriteFieldEffect(ownNext.Continuation, ReceiverWriteSite(operation, ownInstance), _context.ReceiverValue());
            }
            return StructMutationResultValue(operation, ownOld.Value, ownNext);
        }
        if (field == null || instance == null || field.ContainingType is not { } owner ||
            !CSharpOperationSemantics.IsMutableModeledStruct(owner) || !SymbolEqualityComparer.Default.Equals(instance.Type, owner) ||
            _context.Target.MethodKind == MethodKind.Constructor && IsImplicitThis(instance) ||
            Reject(operation, depth) != FrontendAbstention.None || !CanReplaceStructField(owner) ||
            !TryStructStorage(instance, out var storage))
        { return null; }
        if (operation is ISimpleAssignmentOperation simple)
        {
            var right = LowerBodyValue(simple.Value, block, depth + 1);
            if (!right.Classification.IsExact)
            { return right; }
            ReplaceStructField(operation, storage, owner, field, right.Value, right.Continuation);
            return new(right.Value, right.Continuation, FrontendSubsetClassification.Exact);
        }
        var old = Pin(operation, new TotalBodyValue(StructField(operation, owner, field, _factory.Variable(storage), block), block,
            FrontendSubsetClassification.Exact));
        var next = StructMutationNextValue(operation, old.Value, old.Continuation, depth, AdmitStringAppend(operation));
        if (!next.Classification.IsExact)
        { return next; }
        ReplaceStructField(operation, storage, owner, field, next.Value, next.Continuation);
        return StructMutationResultValue(operation, old.Value, next);
    }

    private TotalBodyValue StructMutationNextValue(IOperation operation, IrTerm oldValue, IrBlockId block, int depth,
        bool admitStringAppend)
    {
        if (operation is IIncrementOrDecrementOperation increment)
        { return ApplyClassifiedRule(operation, IncrementRule(increment, oldValue, block), block); }
        if (admitStringAppend)
        { return AppendString((ICompoundAssignmentOperation)operation, oldValue, block, depth); }
        var compound = (ICompoundAssignmentOperation)operation;
        var right = LowerBodyValue(compound.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
        var rule = CompoundRule(compound, oldValue, right.Value, right.Continuation);
        return ApplyClassifiedRule(operation, rule, right.Continuation);
    }

    private static TotalBodyValue StructMutationResultValue(IOperation operation, IrTerm oldValue, TotalBodyValue next)
    {
        return operation is IIncrementOrDecrementOperation { IsPostfix: true }
            ? new(oldValue, next.Continuation, FrontendSubsetClassification.Exact)
            : new(next.Value, next.Continuation, FrontendSubsetClassification.Exact);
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
            if (TryUnmodeledConstructorTarget(simple.Target, allowReadOnly: true, out var targetField))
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
        if (target == null || !TryUnmodeledConstructorTarget(target, allowReadOnly: false, out var field))
        { return null; }
        var old = HavocTemporary(target, block, _context.Type(field!.Type));
        var next = StructMutationNextValue(operation, old, block, depth, AdmitStringAppend(operation));
        if (!next.Classification.IsExact)
        { return next; }
        _builder!.Write(next.Continuation, writeSite, IrWriteRegion.Field);
        return StructMutationResultValue(operation, old, next);

        bool TryUnmodeledConstructorTarget(IOperation candidate, bool allowReadOnly, out IFieldSymbol? resolvedField)
        {
            resolvedField = null;
            var property = candidate as IPropertyReferenceOperation ?? _context.CapturedProperty(candidate);
            if (property is { Arguments.Length: 0 } && IsUnmodeledStructThis(property.Instance) &&
                CSharpOperationSemantics.UnmodeledStructAutoPropertyField(property.Property) is { } backing &&
                backing is { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } &&
                (allowReadOnly || !backing.IsReadOnly) &&
                CSharpOperationSemantics.IsValueDomain(backing.Type))
            {
                resolvedField = backing;
                return true;
            }
            var fieldRef = candidate as IFieldReferenceOperation ?? _context.CapturedField(candidate);
            if (fieldRef == null ||
                fieldRef.Field is not { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } leaf ||
                !CSharpOperationSemantics.IsValueDomain(leaf.Type))
            { return false; }
            if (IsUnmodeledStructThis(fieldRef.Instance))
            {
                if (!allowReadOnly && leaf.IsReadOnly)
                { return false; }
                resolvedField = leaf;
                return true;
            }
            if (!IsWritableStructField(fieldRef))
            { return false; }
            var holder = fieldRef.Instance;
            while (holder is IFieldReferenceOperation nested && IsWritableStructField(nested))
            {
                Spend?.Invoke();
                holder = nested.Instance;
            }
            if (!IsUnmodeledStructThis(holder))
            { return false; }
            resolvedField = leaf;
            return true;
        }
    }

    private TotalBodyValue? StructFieldStore(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation is ISimpleAssignmentOperation { IsRef: false } placeAssignment &&
            placeAssignment.Target is IPropertyReferenceOperation { Arguments.IsEmpty: true } placeProperty &&
            CSharpOperationSemantics.StructAutoPropertyField(placeProperty.Property) is { } placeBacking &&
            !BoundField(placeBacking).IsReadOnly && Reject(operation, depth) == FrontendAbstention.None)
        { return ModeledStructPlaceStore(placeAssignment, placeBacking, placeProperty.Instance, block, depth); }
        if (operation is not ISimpleAssignmentOperation { IsRef: false } assignment ||
            (assignment.Target as IFieldReferenceOperation ?? _context.CapturedField(assignment.Target)) is not { } target ||
            (!IsWritableStructField(target) && (assignment.Target != target || !IsFieldOfUnmodeledStruct(target, allowStructTupleElement: true))) ||
            Reject(operation, depth) != FrontendAbstention.None)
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
        if (assignment.Target != target)
        { return null; }
        if (!CSharpOperationSemantics.IsUnmodeledStruct(target.Field.ContainingType))
        { return ModeledStructPlaceStore(assignment, target.Field, target.Instance, block, depth); }
        if (!TryUnmodeledStructPlace(target.Instance, out var storage, out var held))
        { return null; }
        IrTerm? receiver = null;
        if (held != null && !IsImplicitThis(held.Instance))
        {
            var lowered = LowerBodyValue(held.Instance!, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = lowered.Value;
            block = ApplyGuard(operation, CSharpOperationSemantics.FieldWrite(_factory, receiver, receiver), lowered.Continuation);
        }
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
            Store(block, ReceiverWriteSite(assignment, held.Instance), StructPlaceWriteRegion(held.Instance), held.Field,
                receiver ?? ImplicitReceiver(held.Instance), changed);
        }
    }

    // A modeled struct field place on a heap owner (holder.P.X, including the
    // captured-receiver form produced for nested object initializers) cannot
    // be stored through the struct copy. Read the whole struct field from the
    // owner, replace the leaf field, and write the struct field back.
    private TotalBodyValue? ModeledStructPlaceStore(ISimpleAssignmentOperation assignment, IFieldSymbol leafField,
        IOperation? leafInstance, IrBlockId block, int depth)
    {
        if (Reject(assignment, depth) != FrontendAbstention.None)
        { return null; }
        if (leafInstance is IFlowCaptureReferenceOperation capture && IsStructPlaceLeafField(leafField))
        {
            // The struct value was captured by an object creation (for example
            // `new Point { X = 1 }`): replace the leaf in the captured value
            // and assign the replaced struct back to the capture variable.
            var field = BoundField(leafField);
            var containing = (INamedTypeSymbol)field.ContainingType;
            var storage = _context.Capture(capture.Id, containing);
            var capturedRight = LowerBodyValue(assignment.Value, block, depth + 1);
            if (!capturedRight.Classification.IsExact)
            { return capturedRight; }
            var capturedCurrent = _context.BridgeValue(_factory.Variable(storage), _context.Type(containing));
            var capturedReplaced = CreateStructWithReplacedField(assignment, containing, field, capturedRight.Value, capturedCurrent, capturedRight.Continuation);
            var assigned = _builder!.Assign(capturedRight.Continuation, _context.Site(assignment), storage,
                _context.BridgeValue(capturedReplaced, _factory.GetVariableInfo(storage).Type));
            _builder.Write(capturedRight.Continuation, assigned.Operation, IrWriteRegion.Local);
            return new(capturedRight.Value, capturedRight.Continuation, FrontendSubsetClassification.Exact);
        }
        if (!TryParseStructFieldPlace(leafField, leafInstance, out var chain))
        { return null; }
        var outermostLink = chain[chain.Count - 1];
        if (!TryLowerStructPlaceOwner(assignment, outermostLink.Instance, block, depth, out var owner, out var current, out var failure))
        { return failure; }
        var right = LowerBodyValue(assignment.Value, current, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        current = right.Continuation;
        var outermost = StructPlaceRead(outermostLink.Field, owner!);
        var replaced = ReplaceStructPlaceValue(assignment, chain, outermost, right.Value, current);
        StoreStructPlace(assignment, chain, owner!, replaced, current);
        return new(right.Value, current, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? ModeledStructPlaceMutation(IOperation operation, IFieldReferenceOperation target,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var captured = operation switch
        {
            IIncrementOrDecrementOperation increment => increment.Target != target,
            ICompoundAssignmentOperation compound => compound.Target != target,
            _ => true
        };
        if (operation is ICompoundAssignmentOperation delegateCompound && IsDelegateUpdate(delegateCompound))
        { return null; }
        if (Reject(operation, depth) != FrontendAbstention.None ||
            !TryParseStructFieldPlace(target.Field, target.Instance, out var chain))
        { return null; }
        var outermostLink = chain[chain.Count - 1];
        if (!TryLowerStructPlaceOwner(operation, outermostLink.Instance, block, depth, out var owner, out var current, out var failure))
        { return failure; }
        var outermost = StructPlaceRead(outermostLink.Field, owner!);
        var old = Pin(operation, new TotalBodyValue(ReadStructPlaceLeaf(operation, chain, outermost, current), current,
            FrontendSubsetClassification.Exact)).Value;
        TotalBodyValue next;
        if (operation is IIncrementOrDecrementOperation { IsLifted: true } lifted)
        { next = LiftedMemberIncrement(lifted, old, current); }
        else if (operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation)
        {
            next = StructMutationNextValue(operation, old, current, depth,
                (!captured || IsImplicitThis(outermostLink.Instance)) && AdmitStringAppend(operation));
        }
        else
        { return null; }
        if (!next.Classification.IsExact)
        { return next; }
        current = next.Continuation;
        var fresh = StructPlaceRead(outermostLink.Field, owner!);
        var replaced = ReplaceStructPlaceValue(operation, chain, fresh, next.Value, current);
        StoreStructPlace(operation, chain, owner!, replaced, current);
        return StructMutationResultValue(operation, old, next);
    }

    private bool HasModeledFieldStorageInTargetAssembly(IFieldSymbol field)
    {
        return HasModeledFieldStorage(field) && FieldMember(field) != null &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, _context.Target.ContainingAssembly);
    }

    private bool IsStructPlaceLeafField(IFieldSymbol field)
    {
        field = BoundField(field);
        return field is not { IsStatic: true, IsReadOnly: true, IsVolatile: true, IsFixedSizeBuffer: true } &&
            field.RefKind == RefKind.None && field.ContainingType is INamedTypeSymbol &&
            CSharpOperationSemantics.IsMutableModeledStruct(field.ContainingType) &&
            HasModeledFieldStorageInTargetAssembly(field) &&
            CanReplaceStructField((INamedTypeSymbol)field.ContainingType);
    }

    private bool TryParseStructFieldPlace(IFieldSymbol leafField, IOperation? leafInstance,
        out List<(IFieldSymbol Field, IOperation? Instance)> chain)
    {
        chain = [];
        if (leafInstance == null || !IsStructPlaceLeafField(leafField))
        { return false; }
        leafField = BoundField(leafField);
        chain.Add((leafField, leafInstance));
        while (chain[chain.Count - 1].Instance is IFieldReferenceOperation inner)
        {
            Spend?.Invoke();
            var innerField = BoundField(inner.Field);
            if (innerField.Type is not INamedTypeSymbol innerType ||
                !CSharpOperationSemantics.IsMutableModeledStruct(innerType) ||
                innerField is { IsStatic: true, IsReadOnly: true, IsVolatile: true, IsFixedSizeBuffer: true } ||
                innerField.RefKind != RefKind.None || inner.Instance == null ||
                !HasModeledFieldStorageInTargetAssembly(innerField) ||
                !SymbolEqualityComparer.Default.Equals(innerField.Type, chain[chain.Count - 1].Field.ContainingType) ||
                chain.Count > 8)
            { break; }
            chain.Add((innerField, inner.Instance));
        }
        if (chain.Count < 2 || !chain[chain.Count - 1].Field.ContainingType.IsReferenceType)
        { chain = []; return false; }
        foreach (var (field, _) in chain.Take(chain.Count - 1))
        {
            if (!CanReplaceStructField((INamedTypeSymbol)field.ContainingType))
            { chain = []; return false; }
        }
        return true;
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
            owner = lowered.Value;
            current = lowered.Continuation;
        }
        if (_factory.GetTypeInfo(owner.Type).Kind != IrTypeKind.Reference)
        { owner = null; return false; }
        current = ApplyGuard(operation, CSharpOperationSemantics.FieldWrite(_factory, owner, owner), current);
        return true;
    }

    private IrTerm StructPlaceRead(IFieldSymbol field, IrTerm owner)
    {
        var member = FieldMember(field) ?? throw new InvalidOperationException("A modeled struct field has no slot.");
        return _factory.PureOpaque(member, AsObject(owner));
    }

    private IrTerm ReadStructPlaceLeaf(IOperation operation, List<(IFieldSymbol Field, IOperation? Instance)> chain,
        IrTerm outermostStruct, IrBlockId block)
    {
        var current = outermostStruct;
        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var field = chain[i].Field;
            current = StructField(operation, (INamedTypeSymbol)field.ContainingType, field, current, block);
        }
        return current;
    }

    private IrTerm ReplaceStructPlaceValue(IOperation operation, List<(IFieldSymbol Field, IOperation? Instance)> chain,
        IrTerm outermostStruct, IrTerm leafValue, IrBlockId block)
    {
        var levels = new List<IrTerm> { outermostStruct };
        for (var i = chain.Count - 2; i >= 1; i--)
        {
            var field = chain[i].Field;
            levels.Add(StructField(operation, (INamedTypeSymbol)field.ContainingType, field, levels[levels.Count - 1], block));
        }
        var replaced = CreateStructWithReplacedField(operation, (INamedTypeSymbol)chain[0].Field.ContainingType,
            chain[0].Field, leafValue, levels[levels.Count - 1], block);
        for (var i = 1; i < chain.Count - 1; i++)
        {
            var field = chain[i].Field;
            replaced = CreateStructWithReplacedField(operation, (INamedTypeSymbol)field.ContainingType, field,
                replaced, levels[levels.Count - 1 - i], block);
        }
        return replaced;
    }

    private IrTerm CreateStructWithReplacedField(IOperation operation, INamedTypeSymbol type, IFieldSymbol changed,
        IrTerm value, IrTerm current, IrBlockId block)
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
            if (SymbolEqualityComparer.Default.Equals(field, changed))
            { stored = _context.BridgeValue(value, _factory.GetMemberInfo(slot).ReturnType); }
            else
            {
                var copied = _context.Temporary(_factory.GetMemberInfo(slot).ReturnType);
                _builder!.Assign(block, _context.Site(operation), copied, StructField(operation, type, field, bridged, block));
                stored = _factory.Variable(copied);
            }
            RepositoryParameterGuard.ThrowIfInvalid(!StoreInitializer(field, created, operation, stored, block, fresh: true), nameof(changed));
        }
        return created;
    }

    private static IrWriteRegion StructPlaceWriteRegion(IOperation? instance)
    { return instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field; }

    private void StoreStructPlace(IOperation operation, List<(IFieldSymbol Field, IOperation? Instance)> chain,
        IrTerm owner, IrTerm replaced, IrBlockId block)
    {
        var outermost = chain[chain.Count - 1];
        Store(block, ReceiverWriteSite(operation, outermost.Instance), StructPlaceWriteRegion(outermost.Instance),
            outermost.Field, owner, _context.BridgeValue(replaced, _context.Type(outermost.Field.Type)));
    }

    private static bool IsFieldOfUnmodeledStruct(IFieldReferenceOperation reference, bool allowStructTupleElement = false)
    { return IsWritableStructField(reference, allowStructTupleElement) && CSharpOperationSemantics.IsUnmodeledStruct(reference.Field.ContainingType); }

    private static bool IsWritableStructField(IFieldReferenceOperation reference, bool allowStructTupleElement = false)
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
            allowStructTupleElement && CSharpOperationSemantics.IsFrameworkTupleType(reference.Field.ContainingType) &&
            reference.Field.Type.TypeKind == TypeKind.Struct && CSharpOperationSemantics.IsOpaqueDomain(reference.Field.Type));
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

    private void ReplaceStructField(IOperation operation, IrVarId storage, INamedTypeSymbol type, IFieldSymbol changed, IrTerm value,
        IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(storage.IsDefault, nameof(storage));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        changed = RepositoryParameterGuard.NotNull(changed, nameof(changed));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var created = CreateStructWithReplacedField(operation, type, changed, value, _factory.Variable(storage), block);
        var assigned = _builder!.Assign(block, _context.Site(operation), storage, _context.BridgeValue(created, _factory.GetVariableInfo(storage).Type));
        _builder.Write(block, assigned.Operation, IrWriteRegion.Local);
    }

    private TotalBodyValue? SnapshotStructReceiver(IOperation operation, INamedTypeSymbol type, IrBlockId block)
    {
        if (_context.ReceiverValue() is not { } self || !CanReplaceStructField(type))
        { return null; }
        var allocated = _context.Type(type);
        _factory.RegisterValueStructType(allocated);
        var current = _context.BridgeValue(self, allocated);
        var target = _context.Temporary(allocated);
        _builder!.Allocate(block, _context.StructUpdateSite(operation), allocated, target);
        var created = _factory.Variable(target);
        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
            { continue; }
            Spend?.Invoke();
            var slot = FieldMember(field) ?? throw new InvalidOperationException("A modeled struct field has no slot.");
            var copied = _context.Temporary(_factory.GetMemberInfo(slot).ReturnType);
            _builder.Assign(block, _context.Site(operation), copied, StructField(operation, type, field, current, block));
            RepositoryParameterGuard.ThrowIfInvalid(!StoreInitializer(field, created, operation, _factory.Variable(copied), block, fresh: true), nameof(type));
        }
        return new(created, block, FrontendSubsetClassification.Exact);
    }
}
