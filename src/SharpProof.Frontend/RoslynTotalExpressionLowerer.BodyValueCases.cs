namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrTerm SizeOf(ISizeOfOperation operation, IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = _context.RuntimeType(operation.TypeOperand);
        var primitive = CSharpOperationSemantics.ScalarSpecialType(operand);
        if (primitive == SpecialType.System_Boolean)
        { return _factory.Integer(1); }
        if (CSharpOperationSemantics.TryGetScalarInteger(primitive, out var integer))
        { return _factory.Integer(integer.BitWidth / 8); }
        if (primitive == SpecialType.System_Single)
        { return _factory.Integer(4); }
        if (primitive == SpecialType.System_Double)
        { return _factory.Integer(8); }
        if (primitive == SpecialType.System_Decimal)
        { return _factory.Integer(16); }
        if (primitive is SpecialType.System_IntPtr or SpecialType.System_UIntPtr ||
            operand.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            return _factory.Conditional(Unknown(operation, block), _factory.Integer(4), _factory.Integer(8));
        }
        var size = Unknown(operation, block, _factory.IntegerType);
        return operand.IsUnmanagedType
            ? _factory.Conditional(_factory.Binary(IrBinaryOperator.GreaterThan, size, _factory.Integer(0)), size, _factory.Integer(1))
            : size;
    }

    private TotalBodyValue LowerRectangularArrayInitializer(IArrayCreationOperation creation, IrBlockId block, int depth)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var allocated = AllocateValue(creation, block);
        block = allocated.Continuation;
        var array = (IArrayTypeSymbol)creation.Type!;
        var abstained = LowerDimension(creation.Initializer!, 0);
        if (abstained != null)
        { return abstained.Value; }
        if (!CSharpOperationSemantics.IsScalar(array.ElementType) && !CSharpOperationSemantics.IsFloatingPoint(array.ElementType))
        { ElementWrite(block, _context.FreshWriteSite(creation), allocated.Value); }
        return new(allocated.Value, block, FrontendSubsetClassification.Exact);

        TotalBodyValue? LowerDimension(IArrayInitializerOperation current, int dimension)
        {
            if (dimension < array.Rank - 1)
            {
                foreach (var nested in current.ElementValues)
                {
                    if (LowerDimension((IArrayInitializerOperation)nested, dimension + 1) is { } failed)
                    { return failed; }
                }
                return null;
            }
            foreach (var element in current.ElementValues)
            {
                if (element.ConstantValue.HasValue)
                { continue; }
                var lowered = (AllowOpaqueCalls || ShadowCallSkeleton) && element is IConversionOperation boxing &&
                        CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                    ? LowerOpaqueBoxing(element, boxing, block, depth)
                    : LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(element), block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
                if (StoreAsksObject(array.ElementType, element, exactArray: true))
                {
                    if (!AllowOpaqueCalls)
                    { return Approximate(creation, block, FrontendAbstention.UnsupportedOperationKind); }
                    block = AskObject(element, lowered.Value, block);
                }
            }
            return null;
        }
    }

    private TotalBodyValue LowerRectangularArrayCreation(IArrayCreationOperation creation, IrBlockId block, int depth, int bytesPerElement)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var dimensions = new IrTerm[creation.DimensionSizes.Length];
        IrTerm negative = _factory.Boolean(false);
        IrTerm? exceedsIntMax = null;
        IrTerm beyond = _factory.Boolean(false);
        for (var i = 0; i < dimensions.Length; i++)
        {
            var size = creation.DimensionSizes[i];
            var lowered = LowerBodyValue(size, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            dimensions[i] = i == dimensions.Length - 1 ? lowered.Value : Pin(size, lowered.Value, block);
            var info = _factory.GetTypeInfo(dimensions[i].Type);
            if (info.Signed)
            { negative = Or(negative, _factory.Binary(IrBinaryOperator.LessThan, dimensions[i], _factory.Integer(dimensions[i].Type, 0L))); }
            if (info.Width == 64 || !info.Signed)
            {
                var maxInt = info.Signed
                    ? _factory.Integer(dimensions[i].Type, (long)int.MaxValue)
                    : _factory.Integer(dimensions[i].Type, (ulong)int.MaxValue);
                var over = _factory.Binary(IrBinaryOperator.GreaterThan, dimensions[i], maxInt);
                exceedsIntMax = exceedsIntMax == null ? over : Or(exceedsIntMax, over);
            }
            var maxArray = info.Signed
                ? _factory.Integer(dimensions[i].Type, (long)SmallestMaximumArrayLength)
                : _factory.Integer(dimensions[i].Type, (ulong)SmallestMaximumArrayLength);
            beyond = Or(beyond, _factory.Binary(IrBinaryOperator.GreaterThan, dimensions[i], maxArray));
        }
        block = ApplyGuard(creation, new TotalScalarRule(dimensions[0], [new(IrExceptionKind.Overflow, negative)],
            FrontendSubsetClassification.Exact), block);
        if (exceedsIntMax != null)
        {
            block = ApplyGuard(creation, new TotalScalarRule(dimensions[0], [new(IrExceptionKind.Unknown, exceedsIntMax)],
                FrontendSubsetClassification.Exact), block);
        }
        var wide = _factory.GetOrCreateIntegerType(64, true);
        var limit = _factory.Integer(wide, SmallestMaximumArrayLength / bytesPerElement);
        var count = dimensions[0].Type == wide ? dimensions[0] : _factory.Cast(wide, dimensions[0]);
        for (var i = 1; i < dimensions.Length; i++)
        {
            var next = dimensions[i].Type == wide ? dimensions[i] : _factory.Cast(wide, dimensions[i]);
            count = _factory.Binary(IrBinaryOperator.Multiply, count, next);
            var oversized = _factory.Binary(IrBinaryOperator.GreaterThan, count, limit);
            beyond = Or(beyond, oversized);
            if (i < dimensions.Length - 1)
            { count = Pin(creation, _factory.Conditional(oversized, limit, count), block); }
        }
        block = MayFault(creation, beyond, IrOpaqueCallSite.BeyondMaximumArrayLength, block);
        return AllocateValue(creation, block);
    }

    private TotalBodyValue LowerArrayCreation(IOperation operation, IArrayCreationOperation arrayCreation, IrBlockId block, int depth)
    {
        var dimension = LowerBodyValue(arrayCreation.DimensionSizes[0], block, depth + 1);
        if (!dimension.Classification.IsExact)
        { return Approximate(operation, dimension.Continuation, dimension.Classification.Abstention); }
        block = dimension.Continuation;
        var info = _factory.GetTypeInfo(dimension.Value.Type);
        if (info.Signed)
        {
            var rule = new TotalScalarRule(dimension.Value,
                [new(IrExceptionKind.Overflow, _factory.Binary(IrBinaryOperator.LessThan, dimension.Value, _factory.Integer(dimension.Value.Type, 0L)))],
                FrontendSubsetClassification.Exact);
            block = ApplyGuard(operation, rule, block);
        }
        if (info.Width == 64 || !info.Signed)
        {
            var maxInt = info.Signed
                ? _factory.Integer(dimension.Value.Type, (long)int.MaxValue)
                : _factory.Integer(dimension.Value.Type, (ulong)int.MaxValue);
            var overRule = new TotalScalarRule(dimension.Value,
                [new(IrExceptionKind.Unknown, _factory.Binary(IrBinaryOperator.GreaterThan, dimension.Value, maxInt))],
                FrontendSubsetClassification.Exact);
            block = ApplyGuard(operation, overRule, block);
        }
        block = ExceedsMaximumArrayLength(operation, arrayCreation.DimensionSizes[0], dimension.Value, block);
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        var initialValues = arrayCreation.Initializer == null ? ImmutableArray<IrTerm>.Empty
            : arrayCreation.Initializer.ElementValues.Select(element =>
                CSharpOperationSemantics.Literal(_factory, element.Type, element.ConstantValue.Value)).ToImmutableArray();
        var narrowLength = dimension.Value.Type == _factory.IntegerType ? dimension.Value : _factory.Cast(_factory.IntegerType, dimension.Value);
        var length = arrayCreation.Initializer == null ? narrowLength : _factory.Integer(initialValues.Length);
        var arraySite = _context.Site(operation);
        _builder!.Allocate(block, arraySite, type, target, length, initialValues);
        if (TryAllocationRuntimeType(arrayCreation, out var arrayRuntime) && _context.Type(arrayRuntime) == type)
        {
            RuntimeTypeRelations.RegisterRuntime(_factory, _context.Compilation, type, arrayRuntime, box: false);
            _factory.RegisterAllocationRuntimeType(arraySite, type);
        }
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerElementwiseArray(IOperation operation, ImmutableArray<IOperation> elements, IrBlockId block, int depth)
    {
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        var array = _factory.Variable(target);
        _builder!.Allocate(block, _context.Site(operation), type, target, _factory.Integer(elements.Length));
        for (var index = 0; index < elements.Length; index++)
        {
            var element = elements[index];
            IrTerm value;
            if (!CSharpOperationSemantics.IsScalar(element.Type))
            {
                TotalBodyValue lowered;
                if (element.Type == null && element.ConstantValue is { HasValue: true, Value: null } &&
                    operation.Type is IArrayTypeSymbol nullTarget)
                {
                    lowered = new(_factory.Null(_context.Type(nullTarget.ElementType)), block, FrontendSubsetClassification.Exact);
                }
                else
                {
                    lowered = (AllowOpaqueCalls || ShadowCallSkeleton) && element is IConversionOperation boxing &&
                            CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                        ? LowerOpaqueBoxing(element, boxing, block, depth)
                        : LowerBodyValue(element, block, depth + 1);
                }
                if (!lowered.Classification.IsExact)
                { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
                if (operation.Type is IArrayTypeSymbol created && StoreAsksObject(created.ElementType, element, exactArray: true))
                {
                    if (!AllowOpaqueCalls)
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                    block = AskObject(element, lowered.Value, block);
                }
                if (CSharpOperationSemantics.IsAdmittedArray(operation.Type) &&
                    _factory.GetTypeInfo(type).ElementType == lowered.Value.Type ||
                    operation is IArrayCreationOperation
                    {
                        Parent: IArgumentOperation argument,
                        Type: IArrayTypeSymbol arrayType
                    } &&
                    (arrayType.ElementType.SpecialType == SpecialType.System_String && lowered.Value.Type == _factory.StringType ||
                        arrayType.ElementType.SpecialType == SpecialType.System_Object && argument.Parameter?.IsParams == true &&
                        lowered.Value.Type == _factory.ObjectType))
                { _builder.ElementStore(block, _context.FreshWriteSite(element), array, _factory.Integer(index), lowered.Value); }
                else
                { ElementWrite(block, _context.FreshWriteSite(element), array); }
                continue;
            }
            if (element.ConstantValue.HasValue)
            { value = CSharpOperationSemantics.Literal(_factory, element.Type, element.ConstantValue.Value); }
            else
            {
                var lowered = LowerBodyValue(element, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
                value = lowered.Value;
            }
            _builder.ElementStore(block, _context.FreshWriteSite(element), array, _factory.Integer(index), value);
        }
        return new(array, block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerRepeatedCharacterString(IOperation operation, IObjectCreationOperation stringCreation, IrBlockId block, int depth)
    {
        var arguments = new IrTerm[2];
        foreach (var argument in stringCreation.Arguments.OrderBy(argument => argument.Syntax.SpanStart))
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            var pinned = Pin(argument.Value, lowered);
            arguments[argument.Parameter!.Ordinal] = pinned.Value;
            block = pinned.Continuation;
        }
        var rule = new TotalScalarRule(arguments[1],
            [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, arguments[1], _factory.Integer(0)))],
            FrontendSubsetClassification.Exact);
        block = ApplyGuard(operation, rule, block);
        var count = stringCreation.Arguments.Single(argument => argument.Parameter!.Ordinal == 1).Value;
        if (count.ConstantValue is not { HasValue: true, Value: <= MaximumStringLength })
        {
            block = MayFault(operation, _factory.Binary(IrBinaryOperator.GreaterThan, arguments[1],
                _factory.Integer(MaximumStringLength)), "string:beyond-maximum-length", block);
        }
        var target = _context.Temporary(_factory.StringType);
        var character = stringCreation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0).Value;
        var fill = _factory.Integer(_context.Type(character.Type), (char)character.ConstantValue.Value!);
        _builder!.Allocate(block, _context.Site(operation), _factory.StringType, target, arguments[1], [fill]);
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerExceptionCreation(IOperation operation, IObjectCreationOperation exceptionCreation, IrBlockId block, int depth,
        IMethodSymbol? forwarded = null)
    {
        var argumentValues = ImmutableArray.CreateBuilder<IrTerm>(exceptionCreation.Arguments.Length);
        argumentValues.Count = exceptionCreation.Arguments.Length;
        foreach (var argument in exceptionCreation.Arguments.OrderBy(argument => argument.Syntax.SpanStart))
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            lowered = Pin(operation, lowered);
            argumentValues[argument.Parameter!.Ordinal] = lowered.Value;
            block = lowered.Continuation;
        }
        var values = argumentValues.MoveToImmutable();
        var allocated = AllocateValue(operation, block);
        block = ExceptionConstructorRuntimeEffects(exceptionCreation, values, allocated.Continuation, forwarded);
        return new(allocated.Value, block, allocated.Classification);
    }

    private TotalBodyValue? TryLowerDelegateCreation(IOperation operation, IDelegateCreationOperation creation, IrBlockId block, int depth)
    {
        if (RootClosure?.Matches(creation) == true)
        {
            if (_context.OwnerCapturedStorage(Spend, Calls).IsDefault)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            return RootClosureFrame is { } frame ? AllocateCapturedDelegate(operation, frame, block) : AllocateValue(operation, block);
        }
        if (AnonymousFunctionCreation.Captures(creation, _context.Compilation, default, out var newShape, out var writesCaptures,
            out var unreadWrites, out var referenceWrites) is { } captures)
        {
            var storage = _context.OwnerCapturedStorage(Spend, Calls);
            var unresolvedReferenceWrites = referenceWrites.IsEmpty ? ImmutableArray<ISymbol>.Empty
                : _context.ForgetsCapturedReferences
                    ? referenceWrites.Where(symbol => !_context.HasForgottenCell(symbol)).ToImmutableArray()
                    : referenceWrites;
            var mustBeUnread = unreadWrites.IsEmpty ? unresolvedReferenceWrites
                : unresolvedReferenceWrites.IsEmpty ? unreadWrites
                : unreadWrites.AddRange(unresolvedReferenceWrites);
            if (storage.IsDefault ||
                !mustBeUnread.IsEmpty && !_context.StorageUnreadAfterExposure(mustBeUnread, storage, Spend) ||
                captures && !AdmitsCapturedStorage(storage) && !_context.ForgetsCapturedReferences &&
                !_context.ReferenceStorageUnreadAfterExposure(storage, Spend) &&
                (writesCaptures || newShape || !AnonymousFunctionCreation.IsUnexposedImmediateReturn(creation, _context.Target, Spend, default)))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            return LowerAnonymousFunctionCreation(operation, creation, captures, block);
        }
        if (_context.CaptureOwner == null &&
            AnonymousFunctionCreation.LocalFunctionGroupCaptures(creation, _context.Target, _context.Compilation,
                () => Spend?.Invoke(), default) is { } localCaptures)
        {
            var storage = _context.OwnerCapturedStorage(Spend, Calls);
            return storage.IsDefault || localCaptures && !AdmitsCapturedStorage(storage) &&
                !_context.ForgetsCapturedReferences && !_context.ReferenceStorageUnreadAfterExposure(storage, Spend)
                ? Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind)
                : LowerAnonymousFunctionCreation(operation, creation, localCaptures, block, "method-group");
        }
        if (CSharpOperationSemantics.ClosedExtensionReceiver(creation, _context.Compilation) is { } extensionReceiver)
        {
            var extMethod = ((IMethodReferenceOperation)creation.Target).Method;
            var extOwner = extMethod.ContainingType;
            var bound = DelegateBinding?.Invoke(extMethod) == true;
            var noInit = bound || extOwner.StaticConstructors.Length == 0 ||
                !ShadowCallSkeleton && TypeInitializationFree?.Invoke(extOwner) == true;
            if (noInit || AllowOpaqueCalls && !ShadowCallSkeleton)
            {
                var receiver = LowerExtensionReceiver(extensionReceiver, block, depth + 1);
                if (!receiver.Classification.IsExact)
                { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
                if (!noInit)
                { return LowerInitializingMethodGroup(operation, creation, receiver.Continuation); }
                return CSharpOperationSemantics.DelegateValueIsErased(creation, _context.Compilation)
                    ? new(_factory.Null(_context.Type(operation.Type)), receiver.Continuation, receiver.Classification)
                    : AllocateCapturedDelegate(operation, receiver.Value, receiver.Continuation);
            }
        }
        if (CSharpOperationSemantics.IsValueTypeMethodGroupConversion(creation))
        { return LowerValueTypeDelegateCreation(operation, creation, block, depth); }
        if (CSharpOperationSemantics.IsExplicitDelegateCreation(creation) ||
            CSharpOperationSemantics.IsInstanceMethodGroupConversion(creation) ||
            CSharpOperationSemantics.IsDispatchedMethodGroupConversion(creation) ||
            creation is { Type.TypeKind: TypeKind.Delegate, Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax } &&
                SymbolEqualityComparer.Default.Equals(creation.Type, creation.Target.Type))
        { return LowerExplicitDelegateCreation(operation, creation, block, depth); }
        if (CSharpOperationSemantics.IsStaticMethodGroupConversion(creation) &&
            ((IMethodReferenceOperation)creation.Target).Method is var groupMethod &&
            groupMethod.ContainingType is var groupOwner)
        {
            if (!groupMethod.IsAbstract && !groupMethod.IsVirtual &&
                (groupOwner.StaticConstructors.Length == 0 || !ShadowCallSkeleton && TypeInitializationFree?.Invoke(groupOwner) == true))
            { return LowerAnonymousFunctionCreation(operation, creation, captures: false, block, "method-group"); }
            if (AllowOpaqueCalls && !ShadowCallSkeleton)
            { return LowerInitializingMethodGroup(operation, creation, block); }
        }
        return null;
    }

    private TotalBodyValue LowerExtensionReceiver(IOperation receiver, IrBlockId block, int depth)
    {
        if (receiver is IParenthesizedOperation parenthesized)
        { return LowerExtensionReceiver(parenthesized.Operand, block, depth + 1); }
        if (receiver is ICoalesceOperation coalesce)
        {
            var left = LowerExtensionReceiver(coalesce.Value, block, depth + 1);
            if (!left.Classification.IsExact)
            { return left; }
            var site = _context.Site(coalesce);
            var type = _context.Type(coalesce.Type);
            var merged = _context.Temporary(type);
            var nonNull = _builder!.CreateBlock("coalesce:value");
            var whenNull = _builder.CreateBlock("coalesce:null");
            var join = _builder.CreateBlock("coalesce:join");
            _builder.Branch(left.Continuation, site,
                _factory.Binary(IrBinaryOperator.Equal, left.Value, _factory.Null(left.Value.Type)), whenNull, nonNull);
            _builder.Assign(nonNull, site, merged, left.Value.Type == type ? left.Value : _factory.Cast(type, left.Value));
            _builder.Goto(nonNull, site, join);
            var right = LowerExtensionReceiver(coalesce.WhenNull, whenNull, depth + 1);
            if (!right.Classification.IsExact)
            { return right; }
            _builder.Assign(right.Continuation, site, merged, right.Value.Type == type ? right.Value : _factory.Cast(type, right.Value));
            _builder.Goto(right.Continuation, site, join);
            return new(_factory.Variable(merged), join, FrontendSubsetClassification.Exact);
        }
        return LowerBodyValue(receiver, block, depth + 1);
    }

    private TotalBodyValue LowerValueTypeDelegateCreation(IOperation operation, IDelegateCreationOperation delegateCreation, IrBlockId block, int depth)
    {
        var target = (IMethodReferenceOperation)delegateCreation.Target;
        var instance = target.Instance!;
        if (instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            var receiver = LowerBodyValue(instance, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
            block = receiver.Continuation;
        }
        return CSharpOperationSemantics.DelegateValueIsErased(delegateCreation, _context.Compilation)
            ? new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact)
            : AllocateValue(operation, block);
    }

    private TotalBodyValue LowerExplicitDelegateCreation(IOperation operation, IDelegateCreationOperation delegateCreation, IrBlockId block, int depth)
    {
        var erased = CSharpOperationSemantics.DelegateValueIsErased(delegateCreation, _context.Compilation);
        // A delegate-valued input binds its Invoke method without executing it.
        var target = delegateCreation.Target as IMethodReferenceOperation;
        if ((target == null ? delegateCreation.Target : target.Instance) is { } instance)
        {
            // A constructor's receiver is non-null. Bind it directly only
            // when escape analysis already treats it as potentially shared.
            if (!FreshReceiver && _context.Target is { MethodKind: MethodKind.Constructor, ContainingType.IsReferenceType: true } &&
                IsImplicitThis(instance) && delegateCreation.Target is IMethodReferenceOperation { IsVirtual: false } bound &&
                DelegateBinding?.Invoke(bound.Method) == true && _context.ReceiverValue() is { } constructed)
            {
                return erased
                    ? new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact)
                    : AllocateCapturedDelegate(operation, constructed, block);
            }
            var receiver = LowerBodyValue(instance, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
            if (erased)
            { return new(_factory.Null(_context.Type(operation.Type)), receiver.Continuation, receiver.Classification); }
            IrTerm? mayCheckNull = null;
            if (!CSharpOperationSemantics.DelegateValueEscapesDirectly(delegateCreation))
            {
                var choice = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(receiver.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, choice);
                mayCheckNull = _factory.Variable(choice);
            }
            var exception = target == null ? IrExceptionKind.Argument : CSharpOperationSemantics.NullDelegateReceiverException(target.Method);
            block = ApplyGuard(operation, CSharpOperationSemantics.DelegateReceiver(_factory, receiver.Value, exception, mayCheckNull), receiver.Continuation);
            if (target != null && CSharpOperationSemantics.DelegateTargetMayAskReceiver(target, _context.SpecializeSourceType(instance.Type!)!))
            {
                if (!AllowOpaqueCalls)
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                block = AskObject(operation, receiver.Value, block);
            }
            if (target == null || DelegateBinding?.Invoke(target.Method) == true)
            { return AllocateCapturedDelegate(operation, receiver.Value, block); }
        }
        return erased
            ? new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact)
            : AllocateValue(operation, block);
    }

    private TotalBodyValue LowerAnonymousFunctionCreation(IOperation operation, IDelegateCreationOperation creation, bool captures, IrBlockId block,
        string boundary = "anonymous-function")
    {
        if (captures && !CSharpOperationSemantics.DelegateValueIsErased(creation, _context.Compilation))
        { return AllocateValue(operation, block); }
        return MayAllocate(operation, creation.Type!, block, boundary);
    }

    private TotalBodyValue MayAllocate(IOperation operation, ITypeSymbol type, IrBlockId block, string boundary)
    {
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, boundary);
        if (!ShadowCallSkeleton)
        {
            var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
            _builder!.Call(block, site, null, member, null);
        }
        var value = _context.Temporary(_context.Type(type));
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerExpressionTree(IConversionOperation tree, IrBlockId block)
    {
        const string boundary = "expression-tree";
        var site = _context.OpaqueCallSite(tree, IrOpaqueCallEffects.All, boundary);
        var throws = _context.Temporary(_factory.BooleanType);
        var type = _context.Type(tree.Type);
        var value = _context.Temporary(type);
        if (ShadowCallSkeleton)
        {
            // A skeleton has no call to identify a paired outcome.
            _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        }
        else
        {
            var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                IrOpaqueCallSite.MemberName(boundary), type, true);
            _builder!.Call(block, site, null, member, null);
            _builder.Havoc(block, _context.Site(tree), IrHavocKind.Variables, IrHavocOrigin.Approximation, throws, value);
        }
        var normal = ApplyFaults(tree, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
        return new(_factory.Variable(value), normal, FrontendSubsetClassification.Exact);
    }

    private bool IsOpaqueBoxing(IConversionOperation conversion)
    {
        return conversion is
        {
            IsTryCast: false, OperatorMethod: null,
            Conversion: { Exists: true, IsIdentity: false, IsImplicit: true, IsReference: false, IsUserDefined: false },
            Type: { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Dynamic } target,
            Operand.Type: { IsReferenceType: false, IsRefLikeType: false } source
        } && (source is not ITypeParameterSymbol || conversion.IsImplicit && conversion.Parent is IArgumentOperation) &&
            CSharpOperationSemantics.IsOpaqueDomain(source) &&
            _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
            csharp.ClassifyConversion(source, target.TypeKind == TypeKind.Dynamic ? csharp.ObjectType : target).IsBoxing;
    }

    private TotalBodyValue LowerOpaqueBoxing(IOperation operation, IConversionOperation opaqueBoxing, IrBlockId block, int depth)
    {
        if (IsNullLiteral(opaqueBoxing.Operand) &&
            CompilerIdentityBridge.GetNullableUnderlyingType(opaqueBoxing.Operand.Type) != null)
        { return new(_factory.Null(_context.Type(opaqueBoxing.Type)), block, FrontendSubsetClassification.Exact); }
        var operand = LowerBodyValue(opaqueBoxing.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, "boxing");
        if (!ShadowCallSkeleton)
        {
            var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                IrOpaqueCallSite.MemberName("boxing"), _factory.BooleanType, true);
            _builder!.Call(operand.Continuation, site, null, member, null);
        }
        var boxed = _context.Temporary(_context.Type(opaqueBoxing.Type));
        _builder!.Havoc(operand.Continuation, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, boxed);
        return new(_factory.Variable(boxed), operand.Continuation, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? OpaqueIdentityConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || conversion is not { OperatorMethod: null, IsTryCast: false, Conversion.IsUserDefined: false } ||
            conversion.Operand is ITupleOperation ||
            conversion.Type is not { } target || conversion.Operand.Type is not { } source ||
            !CSharpOperationSemantics.IsOpaqueDomain(target) ||
            !SymbolEqualityComparer.Default.Equals(UnwrapTupleUnderlying(source), UnwrapTupleUnderlying(target)))
        { return null; }
        var kind = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion);
        if (!conversion.Conversion.IsIdentity && !kind.IsConditionalExpression && !kind.IsSwitchExpression &&
            !kind.IsTupleConversion)
        { return null; }
        return LowerBodyValue(conversion.Operand, block, depth + 1);
    }

    private readonly record struct TupleConversionEffect(IMethodSymbol? Operator = null, IrExceptionKind? Fault = null,
        bool Allocates = false, ImmutableArray<TupleConversionEffect> IfPresent = default);

    private TotalBodyValue? LowerTupleConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || conversion is not
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false },
                Operand.Type: { } source,
                Type: { } target
            } ||
            !TryClassifyTupleConversion(conversion, source, target, out var effects))
        { return null; }
        var input = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!input.Classification.IsExact)
        { return Approximate(conversion, input.Continuation, input.Classification.Abstention); }
        var current = ApplyTupleConversionEffects(conversion, effects, input.Continuation);
        return UnknownStructValue(conversion, current);
    }

    private IrBlockId ApplyTupleConversionEffects(IOperation operation, ImmutableArray<TupleConversionEffect> effects, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        foreach (var effect in effects)
        {
            if (effect.Operator is { } method)
            {
                // The tuple value is opaque. Use a fresh argument for the element while retaining the actual call.
                var argument = Unknown(operation, block, _context.Type(method.Parameters[0].Type));
                block = EmitOpaqueCall(operation, method, [argument], block, null, IrOpaqueCallEffects.All).Continuation;
            }
            else if (effect.Fault is { } fault)
            { block = ApplyFaults(operation, [new(fault, Unknown(operation, block))], block); }
            else if (effect.Allocates)
            { AllocationMayHappen(operation, block, "boxing"); }
            else
            { block = ApplyOptionalTupleConversion(operation, effect.IfPresent, block); }
        }
        return block;
    }

    private IrBlockId ApplyOptionalTupleConversion(IOperation operation, ImmutableArray<TupleConversionEffect> effects, IrBlockId block)
    {
        if (effects.IsEmpty)
        { return block; }
        var site = _context.Site(operation);
        var present = _builder!.CreateBlock("tuple:present");
        var join = _builder.CreateBlock("tuple:join");
        _builder.Branch(block, site, Unknown(operation, block), present, join);
        var converted = ApplyTupleConversionEffects(operation, effects, present);
        _builder.Goto(converted, site, join);
        return join;
    }

    private bool TryClassifyTupleConversion(IConversionOperation conversion, ITypeSymbol source, ITypeSymbol target,
        out ImmutableArray<TupleConversionEffect> effects)
    {
        effects = default;
        if (_context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation ||
            !CSharpOperationSemantics.TryGetFrameworkTupleElementTypes(source, out var sourceElements) ||
            !CSharpOperationSemantics.TryGetFrameworkTupleElementTypes(target, out var targetElements) ||
            sourceElements.Length != targetElements.Length)
        { return false; }

        var steps = ImmutableArray.CreateBuilder<TupleConversionEffect>();
        bool? checkedContext = null;

        void SkipWhenNull(int start)
        {
            if (start == steps.Count)
            { return; }
            var present = steps.Skip(start).ToImmutableArray();
            steps.Count = start;
            steps.Add(new(IfPresent: present));
        }

        bool CheckOperator(ITypeSymbol from, ITypeSymbol to, IMethodSymbol? method, int depth)
        {
            if (ShadowCallSkeleton || method is not
                {
                    MethodKind: MethodKind.Conversion, IsStatic: true, IsVirtual: false, IsAbstract: false,
                    ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 1
                } || method.Parameters[0].RefKind != RefKind.None || IsSharpProofApi(method.ContainingNamespace))
            { return false; }
            checkedContext ??= ConversionChecked(conversion);
            if (checkedContext == null)
            { return false; }
            if (checkedContext == true && method.MetadataName == "op_Explicit")
            {
                var checkedOperators = method.ContainingType.GetMembers("op_CheckedExplicit").OfType<IMethodSymbol>();
                method = checkedOperators.FirstOrDefault(candidate => candidate.Parameters.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, method.Parameters[0].Type) &&
                    SymbolEqualityComparer.Default.Equals(candidate.ReturnType, method.ReturnType)) ?? method;
            }
            if (!CanCallOpaqueUserOperator(method))
            { return false; }
            var parameter = method.Parameters[0].Type;
            var result = method.ReturnType;
            if (parameter.IsRefLikeType || result.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(parameter) ||
                !CSharpOperationSemantics.IsValueDomain(result))
            { return false; }

            var start = steps.Count;
            var underlying = CompilerIdentityBridge.GetNullableUnderlyingType(from);
            var lifted = underlying != null && CompilerIdentityBridge.GetNullableUnderlyingType(parameter) == null;
            var optional = lifted && (to.IsReferenceType || CompilerIdentityBridge.GetNullableUnderlyingType(to) != null);
            if (lifted)
            {
                from = underlying!;
                if (!optional)
                { steps.Add(new(Fault: IrExceptionKind.Unknown)); }
            }
            if (!CanStandardConvert(compilation, from, parameter) || !CanStandardConvert(compilation, result, to) ||
                !CheckElement(from, parameter, depth + 1))
            { return false; }
            steps.Add(new(Operator: method));
            if (!CheckElement(result, to, depth + 1))
            { return false; }
            if (optional)
            { SkipWhenNull(start); }
            return true;
        }

        bool CheckPairs(ImmutableArray<ITypeSymbol> fromElements, ImmutableArray<ITypeSymbol> toElements, int depth)
        {
            if (depth > 32 || fromElements.Length != toElements.Length)
            { return false; }
            for (var i = 0; i < fromElements.Length; i++)
            {
                Spend?.Invoke();
                if (!CheckElement(fromElements[i], toElements[i], depth))
                { return false; }
            }
            return true;
        }

        bool CheckElement(ITypeSymbol from, ITypeSymbol to, int depth)
        {
            if (depth > 32)
            { return false; }
            if (SymbolEqualityComparer.Default.Equals(from, to))
            { return true; }
            if (CSharpOperationSemantics.TryGetFrameworkTupleElementTypes(from, out var nestedFrom) &&
                CSharpOperationSemantics.TryGetFrameworkTupleElementTypes(to, out var nestedTo) &&
                nestedFrom.Length == nestedTo.Length)
            { return CheckPairs(nestedFrom, nestedTo, depth + 1); }
            if (from.TypeKind == TypeKind.Dynamic && to.SpecialType == SpecialType.System_Object)
            { return true; }
            if (to.TypeKind == TypeKind.Dynamic)
            {
                if (from.IsReferenceType)
                { return true; }
                if (!from.IsRefLikeType && CSharpOperationSemantics.IsValueDomain(from))
                {
                    steps.Add(new(Allocates: true));
                    return true;
                }
                return false;
            }
            if (from.TypeKind == TypeKind.Dynamic)
            { return false; }
            var standard = compilation.ClassifyConversion(from, to);
            if (!standard.Exists || standard.IsDynamic)
            { return false; }
            if (standard.IsUserDefined)
            { return CheckOperator(from, to, standard.MethodSymbol, depth); }
            if (standard.IsIdentity)
            { return true; }
            if (standard.IsReference)
            {
                if (standard.IsImplicit)
                { return true; }
                if (AsksObject(null, from, to))
                { return false; }
                steps.Add(new(Fault: IrExceptionKind.InvalidCast));
                return true;
            }
            if (standard.IsBoxing)
            {
                if (from.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(from))
                { return false; }
                steps.Add(new(Allocates: true));
                return true;
            }
            if (standard.IsUnboxing)
            {
                if (to.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(to))
                { return false; }
                if (CompilerIdentityBridge.GetNullableUnderlyingType(to) == null)
                { steps.Add(new(Fault: IrExceptionKind.NullReference)); }
                steps.Add(new(Fault: IrExceptionKind.InvalidCast));
                return true;
            }
            if (standard.IsNullable)
            {
                var fromUnderlying = CompilerIdentityBridge.GetNullableUnderlyingType(from);
                var toUnderlying = CompilerIdentityBridge.GetNullableUnderlyingType(to);
                if (fromUnderlying != null && toUnderlying == null)
                {
                    steps.Add(new(Fault: IrExceptionKind.Unknown));
                    return CheckElement(fromUnderlying, to, depth + 1);
                }
                if (fromUnderlying == null && toUnderlying != null)
                { return CheckElement(from, toUnderlying, depth + 1); }
                if (fromUnderlying != null && toUnderlying != null)
                {
                    var start = steps.Count;
                    if (!CheckElement(fromUnderlying, toUnderlying, depth + 1))
                    { return false; }
                    SkipWhenNull(start);
                    return true;
                }
                return false;
            }
            if (standard.IsNumeric || standard.IsEnumeration)
            {
                if (standard.IsImplicit && standard.IsNumeric)
                { return true; }
                checkedContext ??= ConversionChecked(conversion);
                if (checkedContext is not { } isChecked)
                { return false; }
                if (CSharpOperationSemantics.ConversionMayOverflow(from, to, isChecked))
                { steps.Add(new(Fault: IrExceptionKind.Overflow)); }
                return true;
            }
            return false;
        }

        if (!CheckPairs(sourceElements, targetElements, 0))
        { return false; }
        effects = steps.ToImmutable();
        return true;
    }

    private TotalBodyValue? LowerCovariantArrayUpcast(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || !CanWidenArray(conversion) || conversion is not
            {
                IsTryCast: false, OperatorMethod: null,
                Conversion: { IsReference: true, IsImplicit: true },
                Type: IArrayTypeSymbol target,
                Operand.Type: IArrayTypeSymbol source
            } ||
            !(CSharpOperationSemantics.IsReferenceDomain(source) || CSharpOperationSemantics.IsNestedVector(source)) ||
            !(CSharpOperationSemantics.IsReferenceDomain(target) || CSharpOperationSemantics.IsNestedVector(target)))
        { return null; }
        var type = _context.Type(target);
        var needsSequenceApproximation = _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence && _context.Type(source) != type;
        if (needsSequenceApproximation && conversion.Parent is IArgumentOperation { Parent: IInvocationOperation call } &&
            MetadataCallee?.Invoke(call.TargetMethod) != null)
        { return null; }
        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        if (operand.Value.Type == type)
        { return operand; }
        if (_factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence)
        {
            var current = operand.Continuation;
            var site = _context.Site(conversion);
            var isNull = _factory.Binary(IrBinaryOperator.Equal, operand.Value, _factory.Null(operand.Value.Type));
            var result = _context.Temporary(type);
            var nullBlock = _builder!.CreateBlock("array-upcast:null");
            var nonNullBlock = _builder.CreateBlock("array-upcast:array");
            var joinBlock = _builder.CreateBlock("array-upcast:join");
            _builder.Branch(current, site, isNull, nullBlock, nonNullBlock);
            _builder.Assign(nullBlock, site, result, _factory.Null(type));
            _builder.Goto(nullBlock, site, joinBlock);
            _builder.Assign(nonNullBlock, site, result, NonNullSequence(conversion, type, nonNullBlock));
            _builder.Goto(nonNullBlock, site, joinBlock);
            return new(_factory.Variable(result), joinBlock, FrontendSubsetClassification.Exact);
        }
        return _factory.CanCast(type, operand.Value)
            ? new(_factory.Cast(type, operand.Value), operand.Continuation, operand.Classification)
            : Approximate(conversion, operand.Continuation, FrontendAbstention.UnsupportedType);
    }

    private static ITypeSymbol UnwrapTupleUnderlying(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } underlying } ? underlying : type;
    }

    private TotalBodyValue? LowerRange(IRangeOperation range, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || !CSharpOperationSemantics.IsBoundFrameworkType(range.Type, "System.Range", _context.Compilation))
        { return null; }
        if (range.LeftOperand is { } left)
        {
            var lowered = LowerBodyValue(left, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(range, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
        }
        if (range.RightOperand is { } right)
        {
            var lowered = LowerBodyValue(right, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(range, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
        }
        return Capture(range, new(Unknown(range, block, _context.Type(range.Type)), block, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue? LowerFromEndIndex(IUnaryOperation unary, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || unary is not { OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null, Operand.Type.SpecialType: SpecialType.System_Int32 } ||
            !CSharpOperationSemantics.IsBoundFrameworkType(unary.Type, "System.Index", _context.Compilation))
        { return null; }
        var operand = LowerBodyValue(unary.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(unary, operand.Continuation, operand.Classification.Abstention); }
        var current = ApplyRule(unary, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, operand.Value, _factory.Integer(0)))],
            FrontendSubsetClassification.Exact), operand.Continuation).Continuation;
        return Capture(unary, new(Unknown(unary, current, _context.Type(unary.Type)), current, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue? ArrayRangeSlice(IArrayElementReferenceOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var compilation = _context.Compilation ?? access.SemanticModel?.Compilation;
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            access.Indices.Length != 1 ||
            access.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } arrayType ||
            access.Type is not IArrayTypeSymbol { IsSZArray: true } ||
            !CSharpOperationSemantics.IsValueDomain(arrayType.ElementType) ||
            !CSharpOperationSemantics.IsBoundFrameworkType(access.Indices[0].Type, "System.Range", compilation))
        { return null; }
        var receiver = LowerBodyValue(access.ArrayReference, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(access.ArrayReference, receiver);
        block = receiver.Continuation;
        var length = _factory.Length(receiver.Value);
        var isNull = _factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type));
        IrTerm outside;
        if (access.Indices[0] is IRangeOperation range &&
            (range.LeftOperand == null || SliceBound(range.LeftOperand) != null) &&
            (range.RightOperand == null || SliceBound(range.RightOperand) != null))
        {
            var leftBound = SliceBound(range.LeftOperand);
            var rightBound = SliceBound(range.RightOperand);
            IrTerm? leftValue = null;
            IrTerm? rightValue = null;
            if (leftBound is { } lb)
            {
                var lowered = LowerBodyValue(lb.Value, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
                lowered = Pin(lb.Value, lowered);
                block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
                    [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, lowered.Value, _factory.Integer(0)))],
                    FrontendSubsetClassification.Exact), lowered.Continuation).Continuation;
                leftValue = lowered.Value;
            }
            if (rightBound is { } rb)
            {
                var lowered = LowerBodyValue(rb.Value, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
                lowered = Pin(rb.Value, lowered);
                block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
                    [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, lowered.Value, _factory.Integer(0)))],
                    FrontendSubsetClassification.Exact), lowered.Continuation).Continuation;
                rightValue = lowered.Value;
            }
            outside = _factory.Boolean(false);
            if (leftValue != null)
            { outside = Or(outside, _factory.Binary(IrBinaryOperator.GreaterThan, leftValue, length)); }
            if (rightValue != null)
            { outside = Or(outside, _factory.Binary(IrBinaryOperator.GreaterThan, rightValue, length)); }
            var start = leftValue != null ? Offset(leftValue, leftBound!.Value.FromEnd, length) : _factory.Integer(0);
            var end = rightValue != null ? Offset(rightValue, rightBound!.Value.FromEnd, length) : length;
            outside = Or(outside, _factory.Binary(IrBinaryOperator.GreaterThan, start, end));
        }
        else
        {
            var lowered = LowerBodyValue(access.Indices[0], block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            outside = Unknown(access, block);
        }
        block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.Unknown, isNull), new(IrExceptionKind.ArgumentOutOfRange, outside)],
            FrontendSubsetClassification.Exact), block).Continuation;
        AllocationMayHappen(access, block, "array-slice");
        return Capture(access, new(NonNullSequence(access, _context.Type(access.Type), block), block, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue LowerOpaqueTypeTest(IOperation operation, IOperation typeTestOperand, IrBlockId block, int depth)
    {
        var tested = LowerBodyValue(typeTestOperand, block, depth + 1);
        if (!tested.Classification.IsExact)
        { return Approximate(operation, tested.Continuation, tested.Classification.Abstention); }
        var current = tested.Continuation;
        if (AsksObject(typeTestOperand, typeTestOperand.Type, CSharpOperationSemantics.OpaqueTypeTestedType(operation)))
        {
            if (!AllowOpaqueCalls)
            { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
            current = AskObject(operation, tested.Value, current);
        }
        var matched = _context.Temporary(_factory.BooleanType);
        var site = _context.Site(operation);
        if (CSharpOperationSemantics.OpaqueTypeTestMayAllocate(operation, _context.Compilation, Spend))
        {
            const string boundary = "type-test-boxing";
            var allocationSite = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, boundary);
            if (ShadowCallSkeleton)
            {
                site = allocationSite;
            }
            else
            {
                var member = _factory.GetOrCreateMember(
                    _factory.CreateIdentity(),
                    _factory.ObjectType, IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
                _builder!.Call(current, allocationSite, null, member, null);
            }
        }
        _builder!.Havoc(current, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, matched);
        return new(_factory.Variable(matched), current, FrontendSubsetClassification.Exact);
    }
}
