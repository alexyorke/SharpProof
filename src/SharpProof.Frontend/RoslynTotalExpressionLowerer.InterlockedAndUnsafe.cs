namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private const int MaximumFrameworkRefNestingDepth = 32;

    private TotalBodyValue? InterlockedOrUnsafeBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || ShadowCallSkeleton || InConstructionInitializer?.Invoke() == true)
        { return null; }
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || !method.IsStatic || method.MethodKind != MethodKind.Ordinary ||
            method.IsVararg || !method.DeclaringSyntaxReferences.IsEmpty)
        { return null; }
        var compilation = _context.Compilation ?? invocation.SemanticModel?.Compilation;
        var isInterlocked = CSharpOperationSemantics.IsFrameworkInterlocked(method.ContainingType, compilation);
        var isUnsafe = !isInterlocked && CSharpOperationSemantics.IsFrameworkUnsafe(method.ContainingType, compilation);
        if (!isInterlocked && !isUnsafe)
        { return null; }
        var returnsByRef = method.ReturnsByRef || method.ReturnsByRefReadonly;
        var hasRefParameter = method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None);
        if (!hasRefParameter && !(isUnsafe && returnsByRef))
        { return null; }
        if (isInterlocked && returnsByRef)
        { return null; }
        if (isUnsafe && returnsByRef && !IsUnsafeRefValueUse(invocation))
        { return null; }
        var isRoot = RootBody?.Invoke() != false;
        if (!CanLowerFrameworkRefCall(invocation, compilation, isRoot, nesting: 0))
        { return null; }
        var exposed = new List<IrVarId>();
        var seenLocals = new HashSet<IrVarId>();
        var escapedSymbols = isUnsafe && method.Name == "AsPointer" ? new List<ISymbol>() : null;
        var lowered = LowerFrameworkRefCall(invocation, block, depth, exposed, seenLocals, escapedSymbols);
        if (escapedSymbols != null)
        {
            foreach (var symbol in escapedSymbols)
            { _context.MarkEscapedAddress(symbol); }
        }
        return lowered;
    }

    private TotalBodyValue? InterlockedOrUnsafeRefReturn(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || ShadowCallSkeleton || InConstructionInitializer?.Invoke() == true)
        { return null; }
        var compilation = _context.Compilation ?? invocation.SemanticModel?.Compilation;
        if (!CSharpOperationSemantics.IsFrameworkRefProducer(invocation.TargetMethod, compilation))
        { return null; }
        var isRoot = RootBody?.Invoke() != false;
        if (!CanLowerFrameworkRefCall(invocation, compilation, isRoot, nesting: 0))
        { return null; }
        var exposed = new List<IrVarId>();
        var seenLocals = new HashSet<IrVarId>();
        var escapedSymbols = new List<ISymbol>();
        var lowered = LowerFrameworkRefCall(invocation, block, depth, exposed, seenLocals, escapedSymbols);
        foreach (var symbol in escapedSymbols)
        { _context.MarkEscapedAddress(symbol); }
        return lowered.Classification.IsExact
            ? new(_factory.Boolean(true), lowered.Continuation, FrontendSubsetClassification.Exact)
            : lowered;
    }

    private TotalBodyValue? UnsafeRefMutation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || ShadowCallSkeleton || InConstructionInitializer?.Invoke() == true)
        { return null; }
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false, Target: IInvocationOperation assigned } => assigned,
            IIncrementOrDecrementOperation { Target: IInvocationOperation incremented } => incremented,
            ICompoundAssignmentOperation { Target: IInvocationOperation compounded } => compounded,
            _ => null
        };
        if (target == null)
        { return null; }
        var compilation = _context.Compilation ?? target.SemanticModel?.Compilation;
        if (!IsFrameworkUnsafeMutableRefCall(target, compilation) || !IsAdmittedCallType(operation.Type))
        { return null; }
        var isRoot = RootBody?.Invoke() != false;
        if (!CanLowerFrameworkRefCall(target, compilation, isRoot, nesting: 0))
        { return null; }
        var exposed = new List<IrVarId>();
        var seenLocals = new HashSet<IrVarId>();
        var old = LowerFrameworkRefCall(target, block, depth + 1, exposed, seenLocals, escapedSymbols: null);
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        var outputs = ToExposedOutputs(exposed);
        if (operation is ISimpleAssignmentOperation store)
        {
            var right = LowerBodyValue(store.Value, old.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(store, right.Continuation, right.Classification.Abstention); }
            var written = EmitUnsafeRefWrite(store, target.TargetMethod, right.Value, right.Continuation, outputs);
            return new(right.Value, written, FrontendSubsetClassification.Exact);
        }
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
        var updated = EmitUnsafeRefWrite(operation, target.TargetMethod, next.Value, next.Continuation, outputs);
        return new(operation is IIncrementOrDecrementOperation { IsPostfix: true } ? old.Value : next.Value, updated,
            FrontendSubsetClassification.Exact);
    }

    private static bool IsFrameworkUnsafeMutableRefCall(IInvocationOperation invocation, Compilation? compilation)
    {
        var method = invocation.TargetMethod;
        return invocation.Instance == null && method is
        {
            IsStatic: true, MethodKind: MethodKind.Ordinary, IsVararg: false,
            DeclaringSyntaxReferences.IsEmpty: true, ReturnsByRef: true, ReturnsByRefReadonly: false
        } && CSharpOperationSemantics.IsFrameworkUnsafe(method.ContainingType, compilation);
    }

    private bool IsUnsafeRefValueUse(IInvocationOperation invocation)
    {
        var parent = invocation.Parent;
        if (parent == null)
        { return !_context.Target.ReturnsByRef && !_context.Target.ReturnsByRefReadonly; }
        if (parent is IAssignmentOperation assignment &&
            (assignment.Target == invocation || assignment is ISimpleAssignmentOperation { IsRef: true }))
        { return false; }
        if (parent is IIncrementOrDecrementOperation or IAddressOfOperation or IConditionalOperation { IsRef: true })
        { return false; }
        if (parent is IArgumentOperation argument && argument.Parameter is not { RefKind: RefKind.None })
        { return false; }
        if (parent is IVariableInitializerOperation initializer &&
            initializer.Parent is not IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None })
        { return false; }
        if (parent is IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly))
        { return false; }
        if (parent is ITupleOperation tuple && IsDeconstructionTarget(tuple))
        { return false; }
        return true;

        static bool IsDeconstructionTarget(IOperation current)
        {
            for (var cursor = current; cursor != null; cursor = cursor.Parent)
            {
                if (cursor.Parent is IDeconstructionAssignmentOperation deconstruction)
                { return deconstruction.Target == cursor; }
                if (cursor.Parent is not ITupleOperation)
                { break; }
            }
            return false;
        }
    }

    private static bool IsAdmittedCallType(ITypeSymbol? type)
    {
        return type != null && (type.TypeKind == TypeKind.Dynamic || CSharpOperationSemantics.IsValueDomain(type));
    }

    private bool CanLowerFrameworkRefCall(IInvocationOperation invocation, Compilation? compilation, bool isRoot, int nesting)
    {
        if (nesting >= MaximumFrameworkRefNestingDepth)
        { return false; }
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || !method.IsStatic || method.MethodKind != MethodKind.Ordinary ||
            method.IsVararg || !method.DeclaringSyntaxReferences.IsEmpty ||
            !method.ReturnsVoid && !IsAdmittedCallType(method.ReturnType) ||
            MetadataCallee?.Invoke(method) != null)
        { return false; }
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) ||
                !IsAdmittedCallType(parameter.Type))
            { return false; }
            if (parameter.RefKind != RefKind.None &&
                !CanLowerFrameworkRefArgument(argument.Value, parameter.RefKind, compilation, isRoot, nesting))
            { return false; }
        }
        return true;
    }

    private bool CanLowerFrameworkRefArgument(IOperation value, RefKind refKind, Compilation? compilation, bool isRoot, int nesting)
    {
        if (nesting >= MaximumFrameworkRefNestingDepth)
        { return false; }
        value = UnwrapFrameworkRefArgument(value);
        if (value is IFlowCaptureReferenceOperation capture)
        {
            if (_context.CapturedField(value) is { } capturedField)
            { value = capturedField; }
            else if (_context.CapturedArrayElement(value) is { } capturedElement)
            { value = capturedElement; }
            else if (_context.CapturedProperty(value) is { } capturedProperty)
            { value = capturedProperty; }
            else if (_context.StorageCaptureSymbol(capture.Id) is { } capturedSymbol)
            { return CanUseSymbolStorage(capturedSymbol); }
        }
        if (value is IDiscardOperation)
        { return refKind == RefKind.Out; }
        if (value is ILocalReferenceOperation { Local.HasConstantValue: false } or IParameterReferenceOperation)
        { return TryReferenceArgumentStorage(value, out _); }
        if (value is IFieldReferenceOperation fieldRef)
        { return CanLowerFrameworkFieldRef(fieldRef, refKind, compilation, isRoot, nesting); }
        if (value is IArrayElementReferenceOperation element)
        { return isRoot && CanLowerFrameworkArrayElement(element); }
        if (value is IPropertyReferenceOperation property && IsAdmittedSpanElement(property))
        { return isRoot; }
        if (value is IInvocationOperation nested && CSharpOperationSemantics.IsFrameworkRefProducer(nested.TargetMethod, compilation))
        { return CanLowerFrameworkRefCall(nested, compilation, isRoot, nesting + 1); }
        return refKind.IsReadOnlyParameter() && IsAdmittedCallType(value.Type);
    }

    private bool CanUseSymbolStorage(ISymbol symbol)
    {
        if (RootClosure != null && RootClosure.Captures.Contains(symbol, SymbolEqualityComparer.Default))
        { return false; }
        return symbol switch
        {
            IParameterSymbol parameter => _context.HasParameterStorage(parameter),
            ILocalSymbol local => local.RefKind == RefKind.None && !local.HasConstantValue,
            _ => false
        };
    }

    private static bool CanLowerFrameworkArrayElement(IArrayElementReferenceOperation element)
    {
        if (CSharpOperationSemantics.IsModeledElementAccess(element))
        { return true; }
        return element.ArrayReference.Type is IArrayTypeSymbol array && array.Rank == element.Indices.Length &&
            (CSharpOperationSemantics.IsValueDomain(array.ElementType) || CSharpOperationSemantics.IsNestedVector(array)) &&
            element.Indices.All(static index => index.Type?.SpecialType is
                SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte or
                SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_Char or
                SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
                SpecialType.System_IntPtr or SpecialType.System_UIntPtr);
    }

    private bool CanLowerFrameworkFieldRef(IFieldReferenceOperation fieldRef, RefKind refKind, Compilation? compilation,
        bool isRoot, int nesting)
    {
        var field = fieldRef.Field;
        var isRefField = field.RefKind != RefKind.None;
        if (!isRoot || field.IsConst || field.IsFixedSizeBuffer || !IsAdmittedCallType(field.Type) ||
            isRefField && (field.IsStatic || !field.ContainingType.IsRefLikeType ||
                field.RefKind == RefKind.RefReadOnly && !refKind.IsReadOnlyParameter()))
        { return false; }
        if (field.IsStatic)
        {
            if (fieldRef.Instance != null || CSharpOperationSemantics.HasThreadStaticAttribute(field))
            { return false; }
            if (field.IsReadOnly && !refKind.IsReadOnlyParameter() &&
                !(_context.Target.MethodKind == MethodKind.StaticConstructor && IsInitializedOwnType(field.ContainingType)))
            { return false; }
            return field.ContainingType.StaticConstructors.Length == 0 ||
                TypeInitializationFree?.Invoke(field.ContainingType) == true ||
                IsInitializedOwnType(field.ContainingType);
        }
        var implicitThis = IsImplicitThis(fieldRef.Instance) ||
            fieldRef.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            !_context.Target.IsStatic && field.ContainingType.TypeKind == TypeKind.Struct;
        if (field.IsReadOnly && !refKind.IsReadOnlyParameter() &&
            !((_context.Target.MethodKind == MethodKind.Constructor || _context.Target.IsInitOnly) && implicitThis &&
                SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType.OriginalDefinition, field.ContainingType.OriginalDefinition)))
        { return false; }
        if (implicitThis)
        { return true; }
        if (fieldRef.Instance == null)
        { return false; }
        if (field.ContainingType.IsReferenceType)
        { return true; }
        return field.ContainingType.TypeKind == TypeKind.Struct &&
            CanLowerFrameworkRefArgument(fieldRef.Instance, refKind, compilation, isRoot, nesting + 1);
    }

    private static IOperation UnwrapFrameworkRefArgument(IOperation value)
    {
        while (true)
        {
            if (value is IDeclarationExpressionOperation { Expression: { } declared })
            { value = declared; continue; }
            if (value is IParenthesizedOperation parenthesized)
            { value = parenthesized.Operand; continue; }
            return value;
        }
    }

    private static ImmutableArray<(int Ordinal, IrVarId? Local)> ToExposedOutputs(List<IrVarId> locals)
    {
        if (locals.Count == 0)
        { return []; }
        var builder = ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>(locals.Count);
        for (var index = 0; index < locals.Count; index++)
        { builder.Add((-1, locals[index])); }
        return builder.MoveToImmutable();
    }

    private TotalBodyValue LowerFrameworkRefCall(IInvocationOperation invocation, IrBlockId block, int depth,
        List<IrVarId> parentExposed, HashSet<IrVarId> parentSeen, List<ISymbol>? escapedSymbols)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        var arguments = invocation.Arguments;
        var values = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length);
        values.Count = arguments.Length;
        var ordered = OrderOpaqueArguments(arguments);
        var callExposed = new List<IrVarId>();
        var callSeen = new HashSet<IrVarId>();
        for (var step = 0; step < arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = arguments[index];
            var parameter = argument.Parameter!;
            TotalBodyValue lowered;
            if (parameter.RefKind == RefKind.None)
            {
                lowered = TryLowerReferenceArrayArgument(argument, block, depth + 1)
                    ?? LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
                values[index] = Pin(argument.Value, lowered.Value, lowered.Continuation);
                block = lowered.Continuation;
            }
            else
            {
                lowered = LowerFrameworkRefArgument(argument.Value, parameter, block, depth + 1, callExposed, callSeen, escapedSymbols);
                if (!lowered.Classification.IsExact)
                { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
                values[index] = lowered.Value;
                block = lowered.Continuation;
            }
        }
        for (var index = 0; index < callExposed.Count; index++)
        {
            var variable = callExposed[index];
            if (parentSeen.Add(variable))
            { parentExposed.Add(variable); }
        }
        return EmitOpaqueCall(invocation, method, values.MoveToImmutable(), block, null, IrOpaqueCallEffects.All,
            exposedOutputs: ToExposedOutputs(callExposed));
    }

    private TotalBodyValue LowerFrameworkRefArgument(IOperation rawValue, IParameterSymbol parameter, IrBlockId block, int depth,
        List<IrVarId> exposed, HashSet<IrVarId> seenLocals, List<ISymbol>? escapedSymbols)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = UnwrapFrameworkRefArgument(rawValue);
        var defaultTerm = CSharpOperationSemantics.DefaultValue(_factory, _context.Type(parameter.Type));
        if (value is IFlowCaptureReferenceOperation capture)
        {
            if (_context.CapturedField(value) is { } capturedField)
            { value = capturedField; }
            else if (_context.CapturedArrayElement(value) is { } capturedElement)
            { value = capturedElement; }
            else if (_context.CapturedProperty(value) is { } capturedProperty)
            { value = capturedProperty; }
            else if (_context.StorageCaptureSymbol(capture.Id) is { } capturedSymbol)
            {
                var capturedStorage = _context.Variable(capturedSymbol);
                if (seenLocals.Add(capturedStorage))
                { exposed.Add(capturedStorage); }
                escapedSymbols?.Add(capturedSymbol);
                return new(parameter.RefKind == RefKind.Out ? defaultTerm : _factory.Variable(capturedStorage),
                    block, FrontendSubsetClassification.Exact);
            }
        }
        if (value is IDiscardOperation)
        { return new(defaultTerm, block, FrontendSubsetClassification.Exact); }
        if (value is ILocalReferenceOperation { Local.HasConstantValue: false } or IParameterReferenceOperation)
        {
            _ = TryReferenceArgumentStorage(value, out var storage);
            if (seenLocals.Add(storage))
            { exposed.Add(storage); }
            if (escapedSymbols != null)
            {
                ISymbol symbol = value is ILocalReferenceOperation local ? local.Local : ((IParameterReferenceOperation)value).Parameter;
                escapedSymbols.Add(symbol);
            }
            return new(parameter.RefKind == RefKind.Out ? defaultTerm : _factory.Variable(storage),
                block, FrontendSubsetClassification.Exact);
        }
        if (value is IFieldReferenceOperation fieldRef)
        {
            var field = fieldRef.Field;
            if (field.IsStatic)
            { return new(defaultTerm, block, FrontendSubsetClassification.Exact); }
            var implicitThis = IsImplicitThis(fieldRef.Instance) ||
                fieldRef.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
                !_context.Target.IsStatic && field.ContainingType.TypeKind == TypeKind.Struct;
            if (implicitThis)
            {
                if (field.ContainingType.TypeKind == TypeKind.Struct && _context.Receiver is { } self && seenLocals.Add(self.Current))
                { exposed.Add(self.Current); }
                return new(defaultTerm, block, FrontendSubsetClassification.Exact);
            }
            if (field.ContainingType.IsReferenceType)
            {
                var receiver = LowerBodyValue(fieldRef.Instance!, block, depth + 1);
                if (!receiver.Classification.IsExact)
                { return receiver; }
                receiver = Pin(fieldRef.Instance!, receiver);
                var checkedBlock = CheckReceiver(fieldRef, receiver.Value, receiver.Continuation);
                return new(defaultTerm, checkedBlock, FrontendSubsetClassification.Exact);
            }
            var structContainer = LowerFrameworkRefArgument(fieldRef.Instance!, parameter, block, depth + 1, exposed, seenLocals, escapedSymbols);
            return structContainer.Classification.IsExact
                ? new(defaultTerm, structContainer.Continuation, FrontendSubsetClassification.Exact)
                : structContainer;
        }
        if (value is IArrayElementReferenceOperation element)
        {
            var checkCompatibility = parameter.RefKind is RefKind.Ref or RefKind.Out;
            var address = CSharpOperationSemantics.IsModeledElementAccess(element)
                ? ElementAccess(element, null, block, depth + 1, addressOnly: true, readOnlyAddress: !checkCompatibility)
                : LowerWideFrameworkArrayElementAddress(element, block, depth + 1, checkCompatibility);
            return address.Classification.IsExact
                ? new(defaultTerm, address.Continuation, FrontendSubsetClassification.Exact)
                : address;
        }
        if (value is IPropertyReferenceOperation property && IsAdmittedSpanElement(property))
        {
            var address = LowerSpanElement(property, block, depth + 1);
            return address.Classification.IsExact
                ? new(defaultTerm, address.Continuation, FrontendSubsetClassification.Exact)
                : address;
        }
        if (value is IInvocationOperation nested)
        {
            var nestedCall = LowerFrameworkRefCall(nested, block, depth + 1, exposed, seenLocals, escapedSymbols);
            return nestedCall.Classification.IsExact
                ? new(defaultTerm, nestedCall.Continuation, FrontendSubsetClassification.Exact)
                : nestedCall;
        }
        var rvalue = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(value), block, depth + 1);
        return rvalue.Classification.IsExact
            ? new(Pin(value, rvalue.Value, rvalue.Continuation), rvalue.Continuation, FrontendSubsetClassification.Exact)
            : rvalue;
    }

    private TotalBodyValue LowerWideFrameworkArrayElementAddress(IArrayElementReferenceOperation element, IrBlockId block,
        int depth, bool checkCompatibility)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var array = LowerBodyValue(element.ArrayReference, block, depth + 1);
        if (!array.Classification.IsExact)
        { return Approximate(element, array.Continuation, array.Classification.Abstention); }
        array = Pin(element.ArrayReference, array);
        block = array.Continuation;
        foreach (var index in element.Indices)
        {
            var lowered = LowerBodyValue(index, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(element, lowered.Continuation, lowered.Classification.Abstention); }
            block = Pin(index, lowered).Continuation;
        }
        var site = _context.Site(element);
        var outside = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, outside);
        var guard = CSharpOperationSemantics.ElementGuard(_factory, array.Value, null, _factory.Variable(outside));
        var guarded = ApplyClassifiedRule(element, guard, block);
        if (!guarded.Classification.IsExact)
        { return guarded; }
        block = guarded.Continuation;
        var elementType = ((IArrayTypeSymbol)element.ArrayReference.Type!).ElementType;
        if (checkCompatibility && CSharpOperationSemantics.ArrayStoreNeedsCompatibility(elementType))
        {
            var mismatch = _context.Temporary(_factory.BooleanType);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, mismatch);
            block = ApplyRule(element, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.Unknown, _factory.Variable(mismatch))], FrontendSubsetClassification.Exact), block).Continuation;
        }
        return new(guarded.Value, block, guarded.Classification);
    }

    private IrBlockId EmitUnsafeRefWrite(IOperation operation, IMethodSymbol producer, IrTerm value, IrBlockId block,
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposed)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var member = OpaqueCallMember(producer, [value], _factory.BooleanType, out var display);
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, display + ":ref-write");
        _builder!.CallSnapshot(block, site, null, member, null, [value]);
        if (!exposed.IsDefaultOrEmpty)
        { ForgetOutputs(operation, block, exposed); }
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
    }
}
