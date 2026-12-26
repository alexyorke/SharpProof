namespace SharpProof.Frontend;

// Cases of LowerBodyValue that are large enough to read on their own. Each is
// reached from one condition there, in the same order as before.
internal sealed partial class RoslynTotalExpressionLowerer
{
    // new T[n], with or without constant initializer values.
    private TotalBodyValue LowerArrayCreation(IOperation operation, IArrayCreationOperation arrayCreation, IrBlockId block, int depth)
    {
        var dimension = LowerBodyValue(arrayCreation.DimensionSizes[0], block, depth + 1);
        if (!dimension.Classification.IsExact)
        { return Approximate(operation, dimension.Continuation, dimension.Classification.Abstention); }
        var rule = new TotalScalarRule(dimension.Value,
            [new(IrExceptionKind.Overflow, _factory.Binary(IrBinaryOperator.LessThan, dimension.Value, _factory.Integer(0)))],
            FrontendSubsetClassification.Exact);
        block = ApplyRule(operation, rule, dimension.Continuation).Continuation;
        block = ExceedsMaximumArrayLength(operation, arrayCreation.DimensionSizes[0], dimension.Value, block);
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        var initialValues = arrayCreation.Initializer == null ? ImmutableArray<IrTerm>.Empty
            : arrayCreation.Initializer.ElementValues.Select(element =>
                CSharpOperationSemantics.Literal(_factory, element.Type, element.ConstantValue.Value)).ToImmutableArray();
        var length = arrayCreation.Initializer == null ? dimension.Value : _factory.Integer(initialValues.Length);
        var arraySite = _context.Site(operation);
        _builder!.Allocate(block, arraySite, type, target, length, initialValues);
        if (TryAllocationRuntimeType(arrayCreation, out var arrayRuntime) && _context.Type(arrayRuntime) == type)
        {
            RuntimeTypeRelations.RegisterRuntime(_factory, _context.Compilation, type, arrayRuntime, box: false);
            _factory.RegisterAllocationRuntimeType(arraySite, type);
        }
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    // An array initializer or collection expression whose elements are
    // evaluated and stored one by one. A scalar element is stored with its
    // value; a reference element is stored as an effect only.
    private TotalBodyValue LowerElementwiseArray(IOperation operation, ImmutableArray<IOperation> elements, IrBlockId block, int depth)
    {
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        var array = _factory.Variable(target);
        // C# allocates the default array before evaluating its elements.
        // Each element is stored as soon as it is evaluated, so a later
        // element cannot change an earlier value.
        _builder!.Allocate(block, _context.Site(operation), type, target, _factory.Integer(elements.Length));
        for (var index = 0; index < elements.Length; index++)
        {
            var element = elements[index];
            IrTerm value;
            if (!CSharpOperationSemantics.IsScalar(element.Type))
            {
                // A reference element is evaluated, then stored. Its value is not
                // kept: the store names the array this body allocated and forgets
                // memory, as a store of a reference into any other array does.
                var reference = (AllowOpaqueCalls || ShadowCallSkeleton) && element is IConversionOperation boxing &&
                        CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                    ? LowerOpaqueBoxing(element, boxing, block, depth)
                    : LowerBodyValue(element, block, depth + 1);
                if (!reference.Classification.IsExact)
                { return Approximate(operation, reference.Continuation, reference.Classification.Abstention); }
                block = reference.Continuation;
                if (operation.Type is IArrayTypeSymbol created && StoreAsksObject(created.ElementType, element, exactArray: true))
                {
                    if (!AllowOpaqueCalls)
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                    block = AskObject(element, reference.Value, block);
                }
                ElementWrite(block, _context.FreshWriteSite(element), array);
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

    // new string(character, count).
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
        // These faults must reach a surrounding handler, so they are explicit
        // branches rather than the allocation's own length check.
        var rule = new TotalScalarRule(arguments[1],
            [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, arguments[1], _factory.Integer(0)))],
            FrontendSubsetClassification.Exact);
        block = ApplyRule(operation, rule, block).Continuation;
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

    // Construction of a core exception type.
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
        // newobj allocates before the constructor executes. A callback
        // failure must not erase that already observable allocation.
        var allocated = AllocateValue(operation, block);
        block = ExceptionConstructorRuntimeEffects(exceptionCreation, values, allocated.Continuation, forwarded);
        return new(allocated.Value, block, allocated.Classification);
    }

    // An explicit delegate creation from a method group.
    private TotalBodyValue LowerExplicitDelegateCreation(IOperation operation, IDelegateCreationOperation delegateCreation, IrBlockId block, int depth)
    {
        var erased = CSharpOperationSemantics.DelegateValueIsErased(delegateCreation, _context.Compilation);
        if (((IMethodReferenceOperation)delegateCreation.Target).Instance is { } instance)
        {
            var receiver = LowerBodyValue(instance, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
            // Erasure retains receiver evaluation, but no constructor or null check.
            if (erased)
            { return new(_factory.Null(_context.Type(operation.Type)), receiver.Continuation, receiver.Classification); }
            IrTerm? mayCheckNull = null;
            if (!CSharpOperationSemantics.DelegateValueEscapesDirectly(delegateCreation))
            {
                // Release emission can erase an unused constructor and its
                // null check. Preserve both paths; approximation reads may
                // support universal proofs but never concrete refutations.
                var choice = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(receiver.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, choice);
                mayCheckNull = _factory.Variable(choice);
            }
            var target = (IMethodReferenceOperation)delegateCreation.Target;
            var exception = CSharpOperationSemantics.NullDelegateReceiverException(target.Method);
            block = ApplyRule(operation, CSharpOperationSemantics.DelegateReceiver(_factory, receiver.Value, exception, mayCheckNull), receiver.Continuation).Continuation;
            if (CSharpOperationSemantics.DelegateTargetMayAskReceiver(target, _context.SpecializeSourceType(instance.Type!)!))
            {
                if (!AllowOpaqueCalls)
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                block = AskObject(operation, receiver.Value, block);
            }
            if (DelegateBinding?.Invoke(target.Method) == true)
            { return AllocateCapturedDelegate(operation, receiver.Value, block); }
        }
        return erased
            ? new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact)
            : AllocateValue(operation, block);
    }

    // A lambda or anonymous method converted to a delegate. Its body does not
    // run. A capturing one allocates a new delegate each time; a
    // non-capturing one reads the compiler's cached delegate, allocated by
    // whichever evaluation came first, so it may allocate and its value is
    // an unknown reference. Release may drop a store nothing reads, and
    // with it the allocation, so such a capturing one may allocate too.
    private TotalBodyValue LowerAnonymousFunctionCreation(IOperation operation, IDelegateCreationOperation creation, bool captures, IrBlockId block,
        string boundary = "anonymous-function")
    {
        if (captures && !CSharpOperationSemantics.DelegateValueIsErased(creation, _context.Compilation))
        { return AllocateValue(operation, block); }
        return MayAllocate(operation, creation.Type!, block, boundary);
    }

    // An unknown reference from code that may or may not allocate.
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

    // Building an expression tree is a call into the framework that takes
    // nothing from the method. It is an unknown call that may do anything a
    // callee can, and yields an unknown tree.
    private TotalBodyValue LowerExpressionTree(IConversionOperation tree, IrBlockId block)
    {
        const string boundary = "expression-tree";
        var site = _context.OpaqueCallSite(tree, IrOpaqueCallEffects.All, boundary);
        var throws = _context.Temporary(_factory.BooleanType);
        if (!ShadowCallSkeleton)
        {
            var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
            _builder!.Call(block, site, null, member, null);
        }
        var value = _context.Temporary(_context.Type(tree.Type));
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return ApplyRule(tree, new TotalScalarRule(_factory.Variable(value), [new(IrExceptionKind.Unknown, _factory.Variable(throws))],
            FrontendSubsetClassification.Exact), block);
    }

    // An implicit boxing conversion passed as an argument to an opaque call.
    private TotalBodyValue LowerOpaqueBoxing(IOperation operation, IConversionOperation opaqueBoxing, IrBlockId block, int depth)
    {
        if (opaqueBoxing.Operand is IDefaultValueOperation &&
            CompilerIdentityBridge.GetNullableUnderlyingType(opaqueBoxing.Operand.Type) != null)
        { return new(_factory.Null(_context.Type(opaqueBoxing.Type)), block, FrontendSubsetClassification.Exact); }
        var operand = LowerBodyValue(opaqueBoxing.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
        // A box may be elided or reuse a reference. Keep only a possible
        // caller allocation and an unconstrained reference result.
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

    // A type test whose result is unknown.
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
                // The matched result is already unknown. Code this havoc
                // as allocation-only so other effect facets stay known.
                site = allocationSite;
            }
            else
            {
                // This is a possible effect, not a definite allocation.
                // Keep it independent of the unknown Boolean test result.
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
