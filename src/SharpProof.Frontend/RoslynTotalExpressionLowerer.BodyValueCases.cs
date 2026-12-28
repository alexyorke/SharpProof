namespace SharpProof.Frontend;

// Cases of LowerBodyValue that are large enough to read on their own. Each is
// reached from one condition there, in the same order as before.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrTerm SizeOf(ISizeOfOperation operation, IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = _context.RuntimeType(operation.TypeOperand);
        var primitive = CSharpOperationSemantics.ScalarSpecialType(operand);
        // A closed generic call may specialize a type parameter to a primitive
        // or enum even when Roslyn supplied no constant for the declaration.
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
            // The target can run in either a 32-bit or a 64-bit process.
            return _factory.Conditional(Unknown(operation, block), _factory.Integer(4), _factory.Integer(8));
        }
        var size = Unknown(operation, block, _factory.IntegerType);
        // Unmanaged structs, including empty ones, occupy at least one byte.
        // Their padding and layout depend on the runtime.
        return operand.IsUnmanagedType
            ? _factory.Conditional(_factory.Binary(IrBinaryOperator.GreaterThan, size, _factory.Integer(0)), size, _factory.Integer(1))
            : size;
    }

    // The fresh matrix cannot be observed during initialization. Its elements
    // have no modeled storage, but their expressions still run in row order.
    private TotalBodyValue LowerRectangularArrayInitializer(IArrayCreationOperation creation, IrBlockId block, int depth)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var allocated = AllocateValue(creation, block);
        block = allocated.Continuation;
        foreach (var row in creation.Initializer!.ElementValues)
        {
            foreach (var element in ((IArrayInitializerOperation)row).ElementValues)
            {
                if (element.ConstantValue.HasValue)
                { continue; }
                var lowered = LowerBodyValue(element, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
            }
        }
        return new(allocated.Value, block, FrontendSubsetClassification.Exact);
    }

    // All dimensions are evaluated before the allocation can fault. A later
    // expression can change the storage read by an earlier one.
    private TotalBodyValue LowerRectangularArrayCreation(IArrayCreationOperation creation, IrBlockId block, int depth)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var dimensions = new IrTerm[creation.DimensionSizes.Length];
        IrTerm negative = _factory.Boolean(false);
        IrTerm beyond = _factory.Boolean(false);
        for (var i = 0; i < dimensions.Length; i++)
        {
            var size = creation.DimensionSizes[i];
            var lowered = LowerBodyValue(size, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            dimensions[i] = i == dimensions.Length - 1 ? lowered.Value : Pin(size, lowered.Value, block);
            negative = Or(negative, _factory.Binary(IrBinaryOperator.LessThan, dimensions[i], _factory.Integer(0)));
            beyond = Or(beyond, _factory.Binary(IrBinaryOperator.GreaterThan, dimensions[i], _factory.Integer(SmallestMaximumArrayLength)));
        }
        block = ApplyRule(creation, new TotalScalarRule(dimensions[0], [new(IrExceptionKind.Overflow, negative)],
            FrontendSubsetClassification.Exact), block).Continuation;
        // Widen before multiplying. A rectangular allocation can exceed the
        // runtime's size limit even when both dimensions fit individually.
        var wide = _factory.GetOrCreateIntegerType(64, true);
        // Decimal takes sixteen bytes. The other admitted elements take at most eight.
        var bytesPerElement = creation.Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Decimal } ? 16 : 8;
        var limit = _factory.Integer(wide, SmallestMaximumArrayLength / bytesPerElement);
        var count = _factory.Cast(wide, dimensions[0]);
        for (var i = 1; i < dimensions.Length; i++)
        {
            count = _factory.Binary(IrBinaryOperator.Multiply, count, _factory.Cast(wide, dimensions[i]));
            var oversized = _factory.Binary(IrBinaryOperator.GreaterThan, count, limit);
            beyond = Or(beyond, oversized);
            // Remember an oversized prefix even if a later dimension is zero.
            // Clamp before multiplying again so the 64-bit product cannot wrap.
            if (i < dimensions.Length - 1)
            { count = Pin(creation, _factory.Conditional(oversized, limit, count), block); }
        }
        block = MayFault(creation, beyond, IrOpaqueCallSite.BeyondMaximumArrayLength, block);
        // A rectangular array is a fresh opaque reference. Its elements do not share the
        // length or element model of a single-dimensional vector.
        return AllocateValue(creation, block);
    }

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
    // value. Direct string and params object array arguments retain their elements for replay.
    // Other elements are stored as effects only.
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
                // Evaluate each element before the next one can change its value.
                var lowered = (AllowOpaqueCalls || ShadowCallSkeleton) && element is IConversionOperation boxing &&
                        CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                    ? LowerOpaqueBoxing(element, boxing, block, depth)
                    : LowerBodyValue(element, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
                if (operation.Type is IArrayTypeSymbol created && StoreAsksObject(created.ElementType, element, exactArray: true))
                {
                    if (!AllowOpaqueCalls)
                    { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                    block = AskObject(element, lowered.Value, block);
                }
                if (operation is IArrayCreationOperation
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

    // Explicit or implicit boxing of an opaque struct or opaque nullable to
    // object, ValueType or an interface. Modeled boxable values are handled
    // earlier by RuntimeTypeBody, and type parameters by TypeParameterConversion.
    private bool IsOpaqueBoxing(IConversionOperation conversion)
    {
        return conversion is
        {
            IsTryCast: false, OperatorMethod: null,
            Conversion: { Exists: true, IsIdentity: false, IsImplicit: true, IsReference: false, IsUserDefined: false },
            Type: { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Interface } target,
            Operand.Type: { IsReferenceType: false, IsRefLikeType: false } source
        } && (source is not ITypeParameterSymbol || conversion.IsImplicit && conversion.Parent is IArgumentOperation) &&
            CSharpOperationSemantics.IsOpaqueDomain(source) &&
            _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
            csharp.ClassifyConversion(source, target).IsBoxing;
    }

    // A boxing conversion of an opaque struct or opaque nullable value.
    private TotalBodyValue LowerOpaqueBoxing(IOperation operation, IConversionOperation opaqueBoxing, IrBlockId block, int depth)
    {
        if (IsNullLiteral(opaqueBoxing.Operand) &&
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

    // Identity, target-typed conditional/switch branch, and tuple element-rename
    // conversions between opaque types that share the exact same CLR storage type.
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

    private static ITypeSymbol UnwrapTupleUnderlying(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } underlying } ? underlying : type;
    }

    // `a..b`, `a..`, `..b`, `..` building a System.Range value.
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

    // `^n` constructing a System.Index from the end: throws ArgumentOutOfRangeException when n < 0.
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

    // `array[a..b]` / `array[r]` on a one-dimensional array (RuntimeHelpers.GetSubArray):
    // negative written bounds throw ArgumentOutOfRangeException before null is checked;
    // null throws ArgumentNullException; invalid offsets throw ArgumentOutOfRangeException.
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
