using Microsoft.CodeAnalysis.CSharp;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? NativeIntegerConversion(IConversionOperation conversion, IrTerm input, IrBlockId block)
    {
        if (conversion is not
            {
                IsTryCast: false, OperatorMethod: null, Operand.Type: { } source, Type: { } target,
                Conversion: { Exists: true, IsUserDefined: false, IsIdentity: false, IsNullable: false }
            })
        { return null; }
        var fromNative = CSharpOperationSemantics.IsNativeInteger(source);
        var toNative = CSharpOperationSemantics.IsNativeInteger(target);
        if (!fromNative && !toNative)
        { return null; }
        if (CSharpOperationSemantics.IsFloatingPoint(source) || CSharpOperationSemantics.IsFloatingPoint(target))
        {
            if (ConversionChecked(conversion) is not { } floatingChecked)
            { return null; }
            var result = Unknown(conversion, block, _context.Type(target));
            ImmutableArray<TotalThrow> throws = CSharpOperationSemantics.ConversionMayOverflow(source, target, floatingChecked)
                ? [new(IrExceptionKind.Overflow, Unknown(conversion, block, _factory.BooleanType))]
                : [];
            return ApplyClassifiedRule(conversion, new(result, throws, FrontendSubsetClassification.Exact), block);
        }
        if (!fromNative && !CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(source), out _) ||
            !toNative && !CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(target), out _))
        { return null; }
        var check = CSharpOperationSemantics.IsEnum(source) || CSharpOperationSemantics.IsEnum(target)
            ? ConversionChecked(conversion) : conversion.IsChecked;
        if (check is not { } isChecked)
        { return null; }

        // A native input is opaque. Its signed or unsigned 64-bit range includes both possible pointer widths.
        var number = fromNative
            ? Unknown(conversion, block, _factory.GetOrCreateIntegerType(64, source.SpecialType == SpecialType.System_IntPtr))
            : input;
        if (!toNative)
        {
            var rule = CSharpOperationSemantics.ConvertInteger(_factory, number, _context.Type(target), isChecked);
            return ApplyClassifiedRule(conversion, rule, block);
        }

        // A conversion to a native integer must keep the overflow paths of both 32-bit and 64-bit executions.
        var signed = target.SpecialType == SpecialType.System_IntPtr;
        var narrow = CSharpOperationSemantics.ConvertInteger(_factory, number, _factory.GetOrCreateIntegerType(32, signed), isChecked);
        var wide = CSharpOperationSemantics.ConvertInteger(_factory, number, _factory.GetOrCreateIntegerType(64, signed), isChecked);
        if (!narrow.Classification.IsExact || !wide.Classification.IsExact)
        { return Approximate(conversion, block, FrontendAbstention.ConversionMayChangeValue); }
        var value = Unknown(conversion, block, _context.Type(target));
        if (narrow.Throws.IsEmpty && wide.Throws.IsEmpty)
        { return new(value, block, FrontendSubsetClassification.Exact); }
        var is32 = Unknown(conversion, block);
        ImmutableArray<TotalThrow> faults = [
            .. narrow.Throws.Select(fault => new TotalThrow(fault.Kind, And(is32, fault.Condition))),
            .. wide.Throws.Select(fault => new TotalThrow(fault.Kind, And(Not(is32), fault.Condition)))];
        return ApplyClassifiedRule(conversion, new(value, faults, FrontendSubsetClassification.Exact), block);
    }

    private TotalBodyValue? ValueChangingConversion(IConversionOperation conversion, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsValueChangingConversion(conversion) ||
            CSharpOperationSemantics.CheckedContext(conversion, _context.Compilation?.Options.CheckOverflow) is not { } isChecked)
        { return null; }
        var value = Unknown(conversion, block, _context.Type(conversion.Type));
        ImmutableArray<TotalThrow> throws = CSharpOperationSemantics.ConversionMayOverflow(conversion.Operand.Type!, conversion.Type!, isChecked)
            ? [new(IrExceptionKind.Overflow, Unknown(conversion, block, _factory.BooleanType))]
            : [];
        return ApplyClassifiedRule(conversion, new(value, throws, FrontendSubsetClassification.Exact), block);
    }

    private TotalBodyValue? TryLowerUserOperator(IOperation operation, IrBlockId block, int depth)
    {
        if (AllowOpaqueCalls && SourceOperator != null && operation is IConversionOperation
            {
                IsTryCast: false, Conversion: { IsUserDefined: true, IsNullable: false },
                OperatorMethod:
                {
                    DeclaringSyntaxReferences.IsEmpty: false, IsStatic: true, ContainingType.TypeKind: TypeKind.Class or TypeKind.Struct,
                    Parameters.Length: 1
                } convert
            } sourceConversion &&
            LowerSourceUserConversion(sourceConversion, convert, block, depth) is { } userConversionCall)
        { return userConversionCall; }
        if (SourceOperator != null && operation is IBinaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } sourceBinary,
                OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
            } binaryOperator &&
            SourceOperator(operation, sourceBinary, [binaryOperator.LeftOperand, binaryOperator.RightOperand], block, depth) is { } sourceBinaryCall)
        { return sourceBinaryCall; }
        if (AllowOpaqueCalls && operation is IBinaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } liftedSourceBinary, IsLifted: true,
                OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
            } liftedBinaryOperator &&
            EmitLiftedSourceOperator(liftedBinaryOperator, liftedSourceBinary, [liftedBinaryOperator.LeftOperand, liftedBinaryOperator.RightOperand], block, depth) is { } liftedSourceBinaryCall)
        { return liftedSourceBinaryCall; }
        if (SourceOperator != null && operation is IUnaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } sourceUnary, IsLifted: false
            } unaryOperator &&
            SourceOperator(operation, sourceUnary, [unaryOperator.Operand], block, depth) is { } sourceUnaryCall)
        { return sourceUnaryCall; }
        if (AllowOpaqueCalls && operation is IUnaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } liftedSourceUnary, IsLifted: true
            } liftedUnaryOperator &&
            EmitLiftedSourceOperator(liftedUnaryOperator, liftedSourceUnary, [liftedUnaryOperator.Operand], block, depth) is { } liftedSourceUnaryCall)
        { return liftedSourceUnaryCall; }
        if (AllowOpaqueCalls && operation is IBinaryOperation
            {
                IsLifted: false, Type.SpecialType: SpecialType.System_Boolean,
                OperatorMethod: null or { ContainingType.SpecialType: SpecialType.System_Delegate or SpecialType.System_MulticastDelegate }
            } comparison && CSharpOperationSemantics.IsUnmodeledDelegateEquality(comparison))
        { return LowerDelegateEquality(comparison, block, depth); }
        if (operation is IBinaryOperation { OperatorMethod: { } operatorMethod, IsLifted: false } userOperator &&
            !CSharpOperationSemantics.IsUnmodeledDelegateEquality(userOperator) &&
            MetadataOperatorCall(userOperator, operatorMethod, block, depth) is { } operatorCall)
        { return operatorCall; }
        if (operation is IUnaryOperation { OperatorMethod: { } unaryOperatorMethod, IsLifted: false } userUnary &&
            MetadataUnaryOperatorCall(userUnary, unaryOperatorMethod, block, depth) is { } unaryOperatorCall)
        { return unaryOperatorCall; }
        if (operation is IConversionOperation
            {
                IsTryCast: false, Conversion: { IsUserDefined: true, IsNullable: false }, OperatorMethod: { } conversionMethod
            } userConversion &&
            MetadataConversionCall(userConversion, conversionMethod, block, depth) is { } metadataConversion)
        { return metadataConversion; }
        return null;
    }

    private TotalBodyValue LowerDelegateEquality(IBinaryOperation comparison, IrBlockId block, int depth)
    {
        var left = LowerBodyValue(comparison.LeftOperand, block, depth + 1);
        if (!left.Classification.IsExact)
        { return left; }
        // The right operand can assign to the variable read on the left.
        left = Pin(comparison.LeftOperand, left);
        var right = LowerBodyValue(comparison.RightOperand, left.Continuation, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }

        var first = left.Value;
        var second = right.Value;
        if (first.Type != second.Type)
        {
            first = AsObject(first);
            second = AsObject(second);
        }
        var same = _factory.Binary(IrBinaryOperator.Equal, first, second);
        var none = _factory.Null(first.Type);
        var bothPresent = And(_factory.Binary(IrBinaryOperator.NotEqual, first, none),
            _factory.Binary(IrBinaryOperator.NotEqual, second, none));
        // Different non-null objects may have the same ordered invocation list.
        var equal = Or(same, And(bothPresent, Unknown(comparison, right.Continuation)));
        return new(comparison.OperatorKind == BinaryOperatorKind.Equals ? equal : Not(equal),
            right.Continuation, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? LowerSourceUserConversion(IConversionOperation conversion, IMethodSymbol convert, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (conversion.Operand.Type is not { IsRefLikeType: false } operandType ||
            conversion.Type is not { IsRefLikeType: false } resultType ||
            convert.Parameters[0].Type is not { IsRefLikeType: false } paramType ||
            convert.ReturnType is not { IsRefLikeType: false } returnType ||
            !CSharpOperationSemantics.IsValueDomain(operandType) || !CSharpOperationSemantics.IsValueDomain(paramType) ||
            !CSharpOperationSemantics.IsValueDomain(returnType) || !CSharpOperationSemantics.IsValueDomain(resultType))
        { return null; }
        var exactInput = SymbolEqualityComparer.Default.Equals(operandType, paramType);
        var exactOutput = SymbolEqualityComparer.Default.Equals(resultType, returnType);
        if (exactInput && exactOutput)
        { return SourceOperator?.Invoke(conversion, convert, [conversion.Operand], block, depth); }
        if (_context.Compilation is not CSharpCompilation csharp ||
            ConversionChecked(conversion) is not { } isChecked ||
            !exactInput && (!CanStandardConvert(csharp, operandType, paramType) ||
                !IsExactStandardConversion(csharp, operandType, paramType) && HasNoPreconditions?.Invoke(convert, _context) != true) ||
            !exactOutput && !CanStandardConvert(csharp, returnType, resultType))
        { return null; }
        var called = exactInput
            ? SourceOperator?.Invoke(conversion, convert, [conversion.Operand], block, depth)
            : SourceConvertedOperator?.Invoke(conversion, convert, conversion.Operand,
                (value, current) => ApplyStandardConversion(conversion, csharp, value, operandType, paramType, isChecked, current),
                block, depth);
        if (called is not { } converted)
        { return null; }
        if (!converted.Classification.IsExact || exactOutput)
        { return converted; }
        return ApplyStandardConversion(conversion, csharp, converted.Value, returnType, resultType, isChecked, converted.Continuation);
    }

    private static bool CanStandardConvert(CSharpCompilation compilation, ITypeSymbol from, ITypeSymbol to)
    {
        if (SymbolEqualityComparer.Default.Equals(from, to))
        { return true; }
        if (from.IsRefLikeType || to.IsRefLikeType ||
            !CSharpOperationSemantics.IsValueDomain(from) || !CSharpOperationSemantics.IsValueDomain(to))
        { return false; }
        var standard = compilation.ClassifyConversion(from, to);
        if (!standard.Exists || standard.IsUserDefined)
        { return false; }
        if (standard.IsIdentity || standard.IsReference || standard.IsBoxing || standard.IsUnboxing)
        { return true; }
        if (IsNumericOrEnum(from) && IsNumericOrEnum(to))
        { return true; }
        return CompilerIdentityBridge.GetNullableUnderlyingType(to) is { } targetUnderlying &&
            CompilerIdentityBridge.GetNullableUnderlyingType(from) == null &&
            CanStandardConvert(compilation, from, targetUnderlying);
    }

    private static bool IsExactStandardConversion(CSharpCompilation compilation, ITypeSymbol from, ITypeSymbol to)
    {
        if (SymbolEqualityComparer.Default.Equals(from, to))
        { return true; }
        var standard = compilation.ClassifyConversion(from, to);
        if (!standard.Exists || standard.IsUserDefined)
        { return false; }
        if (standard.IsIdentity || standard.IsImplicit && standard.IsReference)
        { return true; }
        return CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(from), out _) &&
            CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(to), out _);
    }

    private TotalBodyValue ApplyStandardConversion(IOperation operation, CSharpCompilation compilation, IrTerm value,
        ITypeSymbol from, ITypeSymbol to, bool isChecked, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (SymbolEqualityComparer.Default.Equals(from, to))
        { return new(value, block, FrontendSubsetClassification.Exact); }
        var targetType = _context.Type(to);
        var standard = compilation.ClassifyConversion(from, to);
        if (standard.IsIdentity)
        { return new(_context.BridgeValue(value, targetType), block, FrontendSubsetClassification.Exact); }
        if (CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(from), out _) &&
            CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(to), out _))
        {
            var rule = CSharpOperationSemantics.ConvertInteger(_factory, value, targetType, isChecked);
            return ApplyClassifiedRule(operation, rule, block);
        }
        if (IsNumericOrEnum(from) && IsNumericOrEnum(to))
        {
            var result = Unknown(operation, block, targetType);
            ImmutableArray<TotalThrow> throws = CSharpOperationSemantics.ConversionMayOverflow(from, to, isChecked)
                ? [new(IrExceptionKind.Overflow, Unknown(operation, block))]
                : [];
            return ApplyClassifiedRule(operation, new(result, throws, FrontendSubsetClassification.Exact), block);
        }
        if (standard.IsReference)
        {
            if (standard.IsImplicit)
            {
                var converted = value.Type == targetType || _factory.GetTypeInfo(targetType).Kind != IrTypeKind.Sequence && _factory.CanCast(targetType, value)
                    ? _context.BridgeValue(value, targetType)
                    : Fresh(operation, targetType, block);
                return new(converted, block, FrontendSubsetClassification.Exact);
            }
            var current = block;
            if (AsksObject(null, from, to))
            { current = AskObject(operation, value, current); }
            var isNull = _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type));
            var fits = Unknown(operation, current);
            current = ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(fits)))],
                FrontendSubsetClassification.Exact), current).Continuation;
            return Capture(operation, new(Fresh(operation, targetType, current), current, FrontendSubsetClassification.Exact));
        }
        if (standard.IsBoxing)
        {
            AllocationMayHappen(operation, block, "boxing");
            return Capture(operation, new(Fresh(operation, targetType, block), block, FrontendSubsetClassification.Exact));
        }
        if (standard.IsUnboxing)
        {
            var isNull = _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type));
            var targetNullable = CompilerIdentityBridge.GetNullableUnderlyingType(to);
            ImmutableArray<TotalThrow> faults = targetNullable != null
                ? [new(IrExceptionKind.InvalidCast, And(Not(isNull), Unknown(operation, block)))]
                : [new(IrExceptionKind.NullReference, isNull), new(IrExceptionKind.InvalidCast, And(Not(isNull), Unknown(operation, block)))];
            var current = ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true), faults,
                FrontendSubsetClassification.Exact), block).Continuation;
            return Capture(operation, new(Fresh(operation, targetType, current), current, FrontendSubsetClassification.Exact));
        }
        if (CompilerIdentityBridge.GetNullableUnderlyingType(to) is { } underlying &&
            CompilerIdentityBridge.GetNullableUnderlyingType(from) == null)
        {
            var inner = ApplyStandardConversion(operation, compilation, value, from, underlying, isChecked, block);
            if (!inner.Classification.IsExact)
            { return inner; }
            return CSharpOperationSemantics.ModeledNullableUnderlying(to) != null
                ? WrapNullable(operation, to, inner.Value, inner.Continuation)
                : Capture(operation, new(Unknown(operation, inner.Continuation, targetType), inner.Continuation, FrontendSubsetClassification.Exact));
        }
        return Approximate(operation, block, FrontendAbstention.ConversionMayChangeValue);
    }

    private TotalBodyValue? LazyUserOperator(IBinaryOperation operation, IMethodSymbol combine, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (combine is not
            {
                MethodKind: MethodKind.UserDefinedOperator, IsStatic: true, IsAbstract: false, IsVirtual: false,
                ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 2
            } ||
            IsSharpProofApi(combine.ContainingNamespace) ||
            combine.ReturnType.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(combine.ReturnType) ||
            combine.Parameters.Any(static p => p.Type.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(p.Type)) ||
            !SymbolEqualityComparer.Default.Equals(combine.ReturnType, operation.Type) ||
            !SymbolEqualityComparer.Default.Equals(combine.Parameters[0].Type, operation.LeftOperand.Type) ||
            !SymbolEqualityComparer.Default.Equals(combine.Parameters[1].Type, operation.RightOperand.Type) ||
            !TryMetadataReadOnlyExposure(operation.LeftOperand, combine.Parameters[0], out var leftExposure) ||
            !TryMetadataReadOnlyExposure(operation.RightOperand, combine.Parameters[1], out var rightExposure))
        { return null; }
        var truthName = operation.OperatorKind == BinaryOperatorKind.ConditionalAnd ? "op_False" : "op_True";
        IMethodSymbol? truthMethod = null;
        for (var type = combine.ContainingType; type != null && truthMethod == null; type = type.BaseType)
        {
            truthMethod = type.GetMembers(truthName).OfType<IMethodSymbol>().FirstOrDefault(candidate =>
                candidate is
                {
                    MethodKind: MethodKind.UserDefinedOperator, IsStatic: true, IsAbstract: false, IsVirtual: false,
                    ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 1,
                    ReturnType.SpecialType: SpecialType.System_Boolean
                } &&
                SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, combine.Parameters[0].Type));
        }
        if (truthMethod == null || IsSharpProofApi(truthMethod.ContainingNamespace) ||
            !TryMetadataReadOnlyExposure(operation.LeftOperand, truthMethod.Parameters[0], out var truthExposure) ||
            !CanCallOpaqueUserOperator(truthMethod) || !CanCallOpaqueUserOperator(combine))
        { return null; }
        var left = LowerBodyValue(operation.LeftOperand, block, depth + 1);
        if (!left.Classification.IsExact)
        { return left; }
        var pinnedLeft = Pin(operation.LeftOperand, left);
        var truthEffects = truthExposure == null && truthMethod.DeclaringSyntaxReferences.IsEmpty
            ? OpaqueEffects?.Invoke(truthMethod) ?? IrOpaqueCallEffects.All
            : IrOpaqueCallEffects.All;
        ImmutableArray<(int Ordinal, IrVarId? Local)> truthExposed = truthExposure is { } te ? [te] : default;
        var truth = EmitOpaqueCall(operation, truthMethod, [pinnedLeft.Value], pinnedLeft.Continuation, null, truthEffects, exposedOutputs: truthExposed);
        var site = _context.Site(operation);
        var targetType = _context.Type(operation.Type);
        var target = _context.Temporary(targetType);
        var shortCircuit = _builder!.CreateBlock("lazy-user:skip");
        var evaluateRight = _builder.CreateBlock("lazy-user:right");
        var join = _builder.CreateBlock("lazy-user:join");
        _builder.Branch(truth.Continuation, site, truth.Value, shortCircuit, evaluateRight);
        _builder.Assign(shortCircuit, site, target, _context.BridgeValue(pinnedLeft.Value, targetType));
        _builder.Goto(shortCircuit, site, join);
        var right = LowerBodyValue(operation.RightOperand, evaluateRight, depth + 1);
        if (!right.Classification.IsExact)
        {
            _builder.Assign(right.Continuation, site, target, _context.BridgeValue(right.Value, targetType));
            _builder.Goto(right.Continuation, site, join);
            return new(_factory.Variable(target), join, right.Classification);
        }
        var hasCombineExposure = leftExposure != null || rightExposure != null;
        ImmutableArray<(int Ordinal, IrVarId? Local)> combineExposed = hasCombineExposure
            ? [.. new[] { leftExposure, rightExposure }.Where(static item => item != null).Select(static item => item!.Value)]
            : default;
        var combineEffects = !hasCombineExposure && combine.DeclaringSyntaxReferences.IsEmpty
            ? OpaqueEffects?.Invoke(combine) ?? IrOpaqueCallEffects.All
            : IrOpaqueCallEffects.All;
        var combined = EmitOpaqueCall(operation, combine, [pinnedLeft.Value, right.Value], right.Continuation, null, combineEffects, exposedOutputs: combineExposed);
        _builder.Assign(combined.Continuation, site, target, _context.BridgeValue(combined.Value, targetType));
        _builder.Goto(combined.Continuation, site, join);
        return new(_factory.Variable(target), join, FrontendSubsetClassification.Exact);
    }

    private bool CanCallOpaqueUserOperator(IMethodSymbol method)
    {
        if (method.DeclaringSyntaxReferences.IsEmpty)
        { return MetadataCallee?.Invoke(method) == null; }
        return (TypeInitializationFree?.Invoke(method.ContainingType) == true || IsInitializedOwnType(method.ContainingType)) &&
            HasNoPreconditions?.Invoke(method, _context) == true;
    }
}
