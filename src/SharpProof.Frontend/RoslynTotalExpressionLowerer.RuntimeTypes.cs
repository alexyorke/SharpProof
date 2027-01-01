using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private static bool IsReferenceInput(ITypeSymbol? type)
    {
        return type is { IsReferenceType: true } && type.TypeKind != TypeKind.Dynamic;
    }

    // C# tests the stored object for a type pattern. Unlike a cast from
    // dynamic, the test never asks the runtime binder for a conversion.
    private ITypeSymbol? PatternInputType(ITypeSymbol? type)
    { return type?.TypeKind == TypeKind.Dynamic ? _context.Compilation?.ObjectType : type; }

    private static bool IsOpaqueStructPatternTarget(ITypeSymbol? type)
    {
        return type is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
            !IsBoxableValue(type);
    }

    private static bool IsBoxableValue(ITypeSymbol? type)
    {
        return type is { IsValueType: true } && CSharpOperationSemantics.ModeledNullableUnderlying(type) == null &&
            (CSharpOperationSemantics.IsScalar(type) || CSharpOperationSemantics.IsModeledStruct(type));
    }

    private ITypeSymbol? BoxedValueType(ITypeSymbol? type)
    {
        var known = type is ITypeParameterSymbol ? _context.KnownValueType(type) : type;
        return IsBoxableValue(known) ? known : null;
    }

    private IrTerm RuntimeTest(IrTerm value, ITypeSymbol target, RuntimeTypeRelations.TestKind kind)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        var tested = kind == RuntimeTypeRelations.TestKind.Reference ? _context.Type(target) : RuntimeTypeRelations.BoxType(_factory, target, kind);
        RuntimeTypeRelations.RegisterTested(_factory, _context.Compilation, tested, target, kind);
        return _factory.TypeTest(_factory.GetTypeInfo(value.Type).Kind == IrTypeKind.Reference ? value : AsObject(value), tested, exact: false);
    }

    private IrTerm RuntimeTypeIs(IrTerm value, ITypeSymbol target)
    {
        return RuntimeTest(value, target,
            target.IsValueType ? RuntimeTypeRelations.TestKind.Box : RuntimeTypeRelations.TestKind.Reference);
    }

    private IrTerm BoxRead(IrTerm box, ITypeSymbol valueType, IrTerm test)
    {
        var type = _context.Type(valueType);
        var read = _factory.PureOpaque(RuntimeTypeRelations.BoxValueField(_factory, type), AsObject(box));
        return _factory.Conditional(test, read, CSharpOperationSemantics.DefaultValue(_factory, type));
    }

    private TotalBodyValue AllocateRuntime(IOperation operation, IrTypeId allocated, IrTypeId runtime, ITypeSymbol symbol, bool box, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RuntimeTypeRelations.RegisterRuntime(_factory, _context.Compilation, runtime, symbol, box);
        var target = _context.Temporary(allocated);
        var site = _context.Site(operation);
        _builder!.Allocate(block, site, allocated, target);
        _factory.RegisterAllocationRuntimeType(site, runtime);
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue AllocateBox(IOperation operation, ITypeSymbol valueType, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        valueType = RepositoryParameterGuard.NotNull(valueType, nameof(valueType));
        if (CSharpOperationSemantics.BoxMayBeErased(operation, _context.Compilation))
        { return MayAllocate(operation, operation.Type!, block, "boxing"); }
        var allocated = AllocateRuntime(operation, _context.Type(operation.Type), RuntimeTypeRelations.BoxType(_factory, valueType),
            valueType, true, block);
        _builder!.FieldStore(block, _context.FreshWriteSite(operation), IrWriteRegion.Field, AsObject(allocated.Value),
            RuntimeTypeRelations.BoxValueField(_factory, value.Type), value);
        return allocated;
    }

    private static bool TryAllocationRuntimeType(IOperation operation, out ITypeSymbol runtime)
    {
        runtime = operation switch
        {
            IObjectCreationOperation { Type: { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Delegate } created } => created,
            IDelegateCreationOperation { Type: { TypeKind: TypeKind.Delegate } created } => created,
            IArrayCreationOperation { Type: IArrayTypeSymbol created } => created,
            _ when CSharpOperationSemantics.EmptyCollectionConstructor(operation) is { } constructor => constructor.ContainingType,
            _ => null!
        };
        return runtime != null && !RuntimeTypeRelationsIsOpen(runtime);
    }

    private static bool RuntimeTypeRelationsIsOpen(ITypeSymbol type)
    {
        return RuntimeTypeRelations.Converts(null, type, false, type, RuntimeTypeRelations.TestKind.Box) == null;
    }

    private TotalBodyValue? RuntimeTypeBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        switch (operation)
        {
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsImplicit: true, IsUserDefined: false } } boxing when
                BoxedValueType(boxing.Operand.Type) is { } boxedType && boxing.Type is { IsReferenceType: true } &&
                boxing.Type is not ITypeParameterSymbol:
                {
                    var value = LowerBodyValue(boxing.Operand, block, depth + 1);
                    return value.Classification.IsExact ? AllocateBox(operation, boxedType, value.Value, value.Continuation)
                        : Approximate(operation, value.Continuation, value.Classification.Abstention);
                }
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false } } unboxing when
                IsReferenceInput(unboxing.Operand.Type) &&
                (IsBoxableValue(unboxing.Type) || CSharpOperationSemantics.ModeledNullableUnderlying(unboxing.Type) is { } nullableTarget && IsBoxableValue(nullableTarget)):
                return Unboxing(operation, unboxing, block, depth);
            case IConversionOperation { OperatorMethod: null, IsTryCast: true } tryCast when IsReferenceInput(tryCast.Operand.Type) &&
                tryCast.Type is { } asType && (asType.IsReferenceType && asType is not ITypeParameterSymbol &&
                        (asType is not IArrayTypeSymbol || AllowOpaqueCalls &&
                            (CSharpOperationSemantics.IsReferenceDomain(asType) || CSharpOperationSemantics.IsJaggedObjectCast(tryCast))) ||
                    CSharpOperationSemantics.ModeledNullableUnderlying(asType) is { } asValue && IsBoxableValue(asValue) ||
                    AllowOpaqueCalls && CompilerIdentityBridge.GetNullableUnderlyingType(asType) is { } opaqueAsValue &&
                        IsOpaqueStructPatternTarget(opaqueAsValue)):
                return TryCast(operation, tryCast, block, depth);
            case IIsTypeOperation { ValueOperand: var tested, TypeOperand: var typeOperand } isType when
                PatternInputType(tested.Type) is { IsReferenceType: true } testedType && TypeTestTarget(typeOperand) is { } matched:
                {
                    var value = LowerBodyValue(tested, block, depth + 1);
                    if (!value.Classification.IsExact)
                    { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
                    var current = value.Continuation;
                    var test = EvaluatePatternTypeTest(operation, tested, testedType, matched, value.Value, ref current);
                    if (test == null)
                    { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
                    return Capture(operation, new(isType.IsNegated ? Not(test) : test, current, FrontendSubsetClassification.Exact));
                }
            case IIsPatternOperation { Value: var discardInput, Pattern: IDiscardPatternOperation } when CSharpOperationSemantics.IsValueDomain(discardInput.Type):
                {
                    var value = LowerBodyValue(discardInput, block, depth + 1);
                    return value.Classification.IsExact
                        ? Capture(operation, new(_factory.Boolean(true), value.Continuation, FrontendSubsetClassification.Exact))
                        : Approximate(operation, value.Continuation, value.Classification.Abstention);
                }
            case IIsPatternOperation { Value: var varInput, Pattern: IDeclarationPatternOperation { MatchesNull: true } varDeclaration } when
                CSharpOperationSemantics.IsValueDomain(varInput.Type):
                return VarPattern(operation, varDeclaration, varInput, block, depth);
            case IIsPatternOperation { Value: var input } pattern when
                PatternInputType(input.Type) is { } inputType && NullPatternPolarity(pattern.Pattern) == null &&
                (input.Type?.TypeKind != TypeKind.Dynamic || TryExtractTypePattern(pattern.Pattern, out _, out _, out _)) &&
                (inputType.IsReferenceType || CSharpOperationSemantics.IsScalar(inputType) ||
                    IsOpenPatternParameter(inputType) && CSharpOperationSemantics.OpaqueTypeTestOperand(operation) == null) &&
                IsTypeTestPattern(inputType, pattern.Pattern, 0):
                return TypePattern(pattern, inputType, block, depth);
            case IIsPatternOperation { Value: var propertyInput } property when
                PatternInputType(propertyInput.Type) is { } propertyType && IsRecursivePatternCandidate(propertyType, property.Pattern):
                return RecursivePattern(operation, property, propertyInput, propertyType, block, depth);
            case IInvocationOperation { Instance: { Type: { } receiverType } receiver, TargetMethod: { Name: "Equals", Parameters.Length: 1 } method, Arguments.Length: 1 } equals when
                CSharpOperationSemantics.IsScalar(receiverType) && !CSharpOperationSemantics.IsEnum(receiverType) &&
                method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, receiverType) &&
                (receiver is ILocalReferenceOperation or IParameterReferenceOperation || receiver.ConstantValue.HasValue):
                {
                    var other = LowerBodyValue(equals.Arguments[0].Value, block, depth + 1);
                    var self = other.Classification.IsExact ? LowerBodyValue(receiver, other.Continuation, depth + 1) : other;
                    if (!self.Classification.IsExact)
                    { return Approximate(operation, self.Continuation, self.Classification.Abstention); }
                    other = new(other.Value, self.Continuation, other.Classification);
                    var boxOfT = RuntimeTest(other.Value, receiverType, RuntimeTypeRelations.TestKind.Box);
                    return Capture(operation, new(_factory.Conditional(boxOfT,
                        _factory.Binary(IrBinaryOperator.Equal, BoxRead(other.Value, receiverType, _factory.Boolean(true)), self.Value),
                        _factory.Boolean(false)), other.Continuation, FrontendSubsetClassification.Exact));
                }
            default:
                return null;
        }
    }

    private TotalBodyValue Unboxing(IOperation operation, IConversionOperation unboxing, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var source = LowerBodyValue(unboxing.Operand, block, depth + 1);
        if (!source.Classification.IsExact)
        { return Approximate(operation, source.Continuation, source.Classification.Abstention); }
        var isNull = _factory.Binary(IrBinaryOperator.Equal, source.Value, _factory.Null(source.Value.Type));
        if (CSharpOperationSemantics.ModeledNullableUnderlying(unboxing.Type) is { } underlying)
        {
            var fits = RuntimeTest(source.Value, underlying, RuntimeTypeRelations.TestKind.Box);
            var checkedFit = ApplyRule(operation, new TotalScalarRule(_factory.Boolean(false),
                [new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(fits)))], FrontendSubsetClassification.Exact), source.Continuation);
            return MaterializeNullable(operation, unboxing.Type!, Not(isNull),
                present => new(BoxRead(source.Value, underlying, fits), present, FrontendSubsetClassification.Exact), checkedFit.Continuation);
        }
        var unboxes = RuntimeTest(source.Value, unboxing.Type!, RuntimeTypeRelations.TestKind.Unbox);
        return ApplyRule(operation, new TotalScalarRule(BoxRead(source.Value, unboxing.Type!, unboxes),
            [new(IrExceptionKind.NullReference, isNull), new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(unboxes)))],
            FrontendSubsetClassification.Exact), source.Continuation);
    }

    private TotalBodyValue? OpaqueUnboxing(IConversionOperation unboxing, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            unboxing is not { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false } } ||
            !IsReferenceInput(unboxing.Operand.Type) ||
            unboxing.Type is not { IsValueType: true, TypeKind: TypeKind.Struct, IsRefLikeType: false } target ||
            IsBoxableValue(target) || CSharpOperationSemantics.ModeledNullableUnderlying(target) != null ||
            !CSharpOperationSemantics.IsValueDomain(target))
        { return null; }
        var nullableUnderlying = CompilerIdentityBridge.GetNullableUnderlyingType(target);
        if (nullableUnderlying is ITypeParameterSymbol)
        { return null; }
        var source = LowerBodyValue(unboxing.Operand, block, depth + 1);
        if (!source.Classification.IsExact)
        { return Approximate(unboxing, source.Continuation, source.Classification.Abstention); }
        var isNull = _factory.Binary(IrBinaryOperator.Equal, source.Value, _factory.Null(source.Value.Type));
        IrBlockId continuation;
        if (nullableUnderlying is { } underlying)
        {
            var fits = RuntimeTest(source.Value, underlying, RuntimeTypeRelations.TestKind.Box);
            continuation = ApplyRule(unboxing, new TotalScalarRule(_factory.Boolean(false),
                [new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(fits)))],
                FrontendSubsetClassification.Exact), source.Continuation).Continuation;
        }
        else
        {
            var unboxes = RuntimeTest(source.Value, target, RuntimeTypeRelations.TestKind.Unbox);
            continuation = ApplyRule(unboxing, new TotalScalarRule(_factory.Boolean(false),
                [new(IrExceptionKind.NullReference, isNull), new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(unboxes)))],
                FrontendSubsetClassification.Exact), source.Continuation).Continuation;
        }
        return Capture(unboxing, new(Unknown(unboxing, continuation, _context.Type(target)), continuation, FrontendSubsetClassification.Exact));
    }

    private IrTerm NonNullSequence(IOperation operation, IrTypeId type, IrBlockId block)
    {
        var made = Fresh(operation, type, block);
        return _factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, made, _factory.Null(type)),
            _factory.EmptyArray(type), made);
    }

    private IrTerm NonNullString(IOperation operation, IrBlockId block)
    {
        var made = Fresh(operation, _factory.StringType, block);
        return _factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, made, _factory.Null(_factory.StringType)),
            _factory.String(""), made);
    }

    private TotalBodyValue? ReferenceDowncastBody(IConversionOperation downcast, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || downcast is not
            {
                IsTryCast: false, OperatorMethod: null,
                Conversion: { IsReference: true, IsImplicit: false },
                Type: { } target, Operand.Type: { } source
            } || target.SpecialType == SpecialType.System_Object ||
            !CSharpOperationSemantics.IsReferenceDomain(source) ||
            !CSharpOperationSemantics.IsReferenceDomain(target) && !CSharpOperationSemantics.IsJaggedObjectCast(downcast))
        { return null; }
        var operand = LowerBodyValue(downcast.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(downcast, operand.Continuation, operand.Classification.Abstention); }
        var current = operand.Continuation;
        var fits = !RuntimeTypeRelationsIsOpen(target)
            ? RuntimeTest(operand.Value, target, RuntimeTypeRelations.TestKind.Reference)
            : Unknown(downcast, current);
        var isNull = _factory.Binary(IrBinaryOperator.Equal, operand.Value, _factory.Null(operand.Value.Type));
        current = ApplyRule(downcast, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.InvalidCast, And(Not(isNull), Not(fits)))],
            FrontendSubsetClassification.Exact), current).Continuation;
        var type = _context.Type(target);
        if (_factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence && operand.Value.Type != type)
        {
            var site = _context.Site(downcast);
            var result = _context.Temporary(type);
            var nullBlock = _builder!.CreateBlock("downcast:null");
            var nonNullBlock = _builder.CreateBlock("downcast:array");
            var joinBlock = _builder.CreateBlock("downcast:join");
            _builder.Branch(current, site, isNull, nullBlock, nonNullBlock);
            _builder.Assign(nullBlock, site, result, _factory.Null(type));
            _builder.Goto(nullBlock, site, joinBlock);
            _builder.Assign(nonNullBlock, site, result, NonNullSequence(downcast, type, nonNullBlock));
            _builder.Goto(nonNullBlock, site, joinBlock);
            return new(_factory.Variable(result), joinBlock, FrontendSubsetClassification.Exact);
        }
        return Capture(downcast, new(_context.BridgeValue(operand.Value, type), current, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue TryCast(IOperation operation, IConversionOperation tryCast, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var source = LowerBodyValue(tryCast.Operand, block, depth + 1);
        if (!source.Classification.IsExact)
        { return Approximate(operation, source.Continuation, source.Classification.Abstention); }
        if (CSharpOperationSemantics.ModeledNullableUnderlying(tryCast.Type) is { } underlying)
        {
            var fits = RuntimeTest(source.Value, underlying, RuntimeTypeRelations.TestKind.Box);
            return MaterializeNullable(operation, tryCast.Type!, fits,
                present => new(BoxRead(source.Value, underlying, fits), present, FrontendSubsetClassification.Exact), source.Continuation);
        }
        var type = _context.Type(tryCast.Type);
        if (CompilerIdentityBridge.GetNullableUnderlyingType(tryCast.Type) != null)
        { return Capture(operation, new(Unknown(operation, source.Continuation, type), source.Continuation, FrontendSubsetClassification.Exact)); }
        var current = source.Continuation;
        var asks = AsksObject(tryCast.Operand, tryCast.Operand.Type, tryCast.Type);
        if (asks && !AllowOpaqueCalls)
        { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
        var test = asks ? AskedTest(operation, source.Value, ref current)
            : RuntimeTest(source.Value, tryCast.Type!, RuntimeTypeRelations.TestKind.Reference);
        if (_factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence && source.Value.Type != type)
        {
            var site = _context.Site(operation);
            var result = _context.Temporary(type);
            var matchedBlock = _builder!.CreateBlock("as:matched");
            var missedBlock = _builder.CreateBlock("as:missed");
            var joinBlock = _builder.CreateBlock("as:join");
            _builder.Branch(current, site, test, matchedBlock, missedBlock);
            _builder.Assign(matchedBlock, site, result, NonNullSequence(operation, type, matchedBlock));
            _builder.Goto(matchedBlock, site, joinBlock);
            _builder.Assign(missedBlock, site, result, _factory.Null(type));
            _builder.Goto(missedBlock, site, joinBlock);
            return new(_factory.Variable(result), joinBlock, FrontendSubsetClassification.Exact);
        }
        return Capture(operation, new(_factory.Conditional(test, _context.BridgeValue(source.Value, type), _factory.Null(type)),
            current, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue VarPattern(IOperation operation, IDeclarationPatternOperation declaration, IOperation input,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        if (declaration.DeclaredSymbol is ILocalSymbol declared)
        { BindPatternLocal(operation, declared, value.Value, value.Continuation); }
        return Capture(operation, new(_factory.Boolean(true), value.Continuation, FrontendSubsetClassification.Exact));
    }

    private void BindPatternLocal(IOperation operation, ILocalSymbol declared, IrTerm value, IrBlockId block)
    {
        var target = _context.Variable(declared);
        var mutation = _builder!.Assign(block, _context.Site(operation), target, _context.BridgeValue(value, _factory.GetVariableInfo(target).Type));
        _builder.Write(block, mutation.Operation, IrWriteRegion.Local);
    }

    private static bool TryExtractTypePattern(IPatternOperation pattern, out ITypeSymbol matched, out ILocalSymbol? declared, out bool negated)
    {
        var core = pattern is INegatedPatternOperation not ? not.Pattern : pattern;
        negated = core != pattern;
        (matched, declared) = core switch
        {
            IDeclarationPatternOperation { MatchesNull: false } declaration =>
                (declaration.MatchedType!, declaration.DeclaredSymbol as ILocalSymbol),
            ITypePatternOperation type => (type.MatchedType, null),
            IRecursivePatternOperation { DeconstructSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } recursive =>
                (recursive.MatchedType, recursive.DeclaredSymbol as ILocalSymbol),
            _ => (null!, null)
        };
        return matched != null;
    }

    private TotalBodyValue TypePattern(IIsPatternOperation operation, ITypeSymbol inputType, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = LowerBodyValue(operation.Value, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        value = Capture(operation.Value, value);
        var current = value.Continuation;
        if (inputType is ITypeParameterSymbol { IsReferenceType: false })
        { AllocationMayHappen(operation, current, "type-test-boxing"); }
        var test = TypeTestPattern(operation, operation.Pattern, inputType, value.Value, ref current, depth + 1);
        return test == null
            ? Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind)
            : Capture(operation, new(test, current, FrontendSubsetClassification.Exact));
    }

    private void BindNarrowedPatternLocal(IOperation operation, ITypeSymbol? inputType, ITypeSymbol matched, ILocalSymbol declared,
        IrTerm value, IrTerm test, ref IrBlockId current)
    {
        var type = _context.Type(matched);
        if (inputType is ITypeParameterSymbol { IsReferenceType: false } || matched is ITypeParameterSymbol || IsOpaqueStructPatternTarget(matched) ||
            _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence && value.Type != type)
        {
            var site = _context.Site(operation);
            var matchedBlock = _builder!.CreateBlock("pattern:matched");
            var missedBlock = _builder.CreateBlock("pattern:missed");
            var joinBlock = _builder.CreateBlock("pattern:join");
            _builder.Branch(current, site, test, matchedBlock, missedBlock);
            var bound = _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence
                ? NonNullSequence(operation, type, matchedBlock)
                : matched.SpecialType == SpecialType.System_String
                    ? NonNullString(operation, matchedBlock)
                    : Fresh(operation, type, matchedBlock);
            BindPatternLocal(operation, declared, bound, matchedBlock);
            _builder.Goto(matchedBlock, site, joinBlock);
            BindPatternLocal(operation, declared, CSharpOperationSemantics.DefaultValue(_factory, type), missedBlock);
            _builder.Goto(missedBlock, site, joinBlock);
            current = joinBlock;
        }
        else
        { BindPatternLocal(operation, declared, NarrowPatternValue(operation, inputType, matched, value, test, current), current); }
    }

    private bool CanMatchPatternType(ITypeSymbol? inputType, ITypeSymbol matched, ILocalSymbol? declared)
    {
        var opaqueParameter = matched is ITypeParameterSymbol { AllowsRefLikeType: false } && !IsSpecialized(matched);
        if (matched.TypeKind == TypeKind.Dynamic ||
            !(matched.IsReferenceType || IsBoxableValue(matched) || IsOpaqueStructPatternTarget(matched) || opaqueParameter))
        { return false; }
        return declared == null || declared.RefKind == RefKind.None &&
            RootClosure?.Captures.Contains(declared, SymbolEqualityComparer.Default) != true &&
            !(matched is IArrayTypeSymbol && !SymbolEqualityComparer.Default.Equals(inputType, matched) &&
                !(AllowOpaqueCalls && (CSharpOperationSemantics.IsReferenceDomain(matched) ||
                    inputType?.SpecialType == SpecialType.System_Object && CSharpOperationSemantics.IsJaggedPatternLocal(declared))));
    }

    private IrTerm? EvaluatePatternTypeTest(IOperation operation, IOperation? input, ITypeSymbol? inputType, ITypeSymbol matched,
        IrTerm value, ref IrBlockId block)
    {
        var asks = AsksObject(input, inputType, matched);
        if (asks && !AllowOpaqueCalls)
        { return null; }
        if (inputType is ITypeParameterSymbol { IsReferenceType: false })
        {
            if (asks)
            { block = AskObject(operation, value, block); }
            var match = Unknown(operation, block);
            return inputType.IsValueType ? match
                : And(_factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), match);
        }
        if (asks)
        { return AskedTest(operation, value, ref block); }
        if (matched is ITypeParameterSymbol)
        { return And(_factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), Unknown(operation, block)); }
        return TypeTest(value, inputType, matched);
    }

    private IrTerm NarrowPatternValue(IOperation operation, ITypeSymbol? inputType, ITypeSymbol matched, IrTerm value,
        IrTerm test, IrBlockId block)
    {
        var type = _context.Type(matched);
        if (matched is ITypeParameterSymbol || IsOpaqueStructPatternTarget(matched))
        {
            var opaque = _context.Temporary(type);
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, opaque);
            return _factory.Variable(opaque);
        }
        if (value.Type == type && SymbolEqualityComparer.Default.Equals(inputType, matched))
        { return value; }
        return matched.IsReferenceType
            ? _factory.Conditional(test, _context.BridgeValue(value, type), _factory.Null(type))
            : BoxRead(value, matched, test);
    }

    private IrTerm TypeTest(IrTerm value, ITypeSymbol? inputType, ITypeSymbol matched)
    {
        if (inputType is { IsValueType: true } && SymbolEqualityComparer.Default.Equals(inputType, matched))
        { return _factory.Boolean(true); }
        return inputType != null && _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
            csharp.ClassifyConversion(inputType, matched) is { IsImplicit: true } conversion && (conversion.IsIdentity || conversion.IsReference)
            ? _factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type))
            : RuntimeTypeIs(value, matched);
    }

    private ITypeSymbol? TypeTestTarget(ITypeSymbol type)
    {
        var target = CompilerIdentityBridge.GetNullableUnderlyingType(type) ?? type;
        return target.TypeKind != TypeKind.Dynamic &&
            (target.IsReferenceType || IsBoxableValue(target) || IsOpaqueStructPatternTarget(target) || IsOpenPatternParameter(target))
            ? target : null;
    }

    private bool IsOpenPatternParameter(ITypeSymbol? type)
    {
        return AllowOpaqueCalls && type is ITypeParameterSymbol { AllowsRefLikeType: false } && !IsSpecialized(type);
    }

    private bool IsTypeTestPattern(ITypeSymbol inputType, IPatternOperation pattern, int depth)
    {
        if (depth >= 256)
        { return false; }
        if (pattern is INegatedPatternOperation negated)
        { return IsTypeTestPattern(inputType, negated.Pattern, depth + 1); }
        if (pattern is IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } binary)
        {
            return IsTypeTestPattern(inputType, binary.LeftPattern, depth + 1) &&
                IsTypeTestPattern(inputType, binary.RightPattern, depth + 1);
        }
        if (TryExtractTypePattern(pattern, out var matched, out var declared, out _))
        {
            return (matched is not ITypeParameterSymbol || IsOpenPatternParameter(matched)) &&
                (!CSharpOperationSemantics.IsScalar(inputType) || SymbolEqualityComparer.Default.Equals(inputType, matched)) &&
                CanMatchPatternType(inputType, matched, declared);
        }
        if (CSharpOperationSemantics.IsScalar(pattern.InputType))
        {
            return pattern is IConstantPatternOperation or IRelationalPatternOperation &&
                (inputType.IsReferenceType || SymbolEqualityComparer.Default.Equals(inputType, pattern.InputType));
        }
        return pattern is IConstantPatternOperation constant &&
            (constant.Value.ConstantValue is { HasValue: true, Value: null } ||
                inputType.IsReferenceType && inputType.SpecialType != SpecialType.System_String && AllowOpaqueCalls &&
                IsReferenceConstantPattern(constant));
    }

    private bool IsReferenceConstantPattern(IConstantPatternOperation constant)
    {
        if (constant.Value.ConstantValue is { HasValue: true, Value: string text })
        { return Utf16WellFormedness.IsWellFormed(text); }
        return constant.Value.Type is { } constantType &&
            (IsBoxableValue(constantType) &&
                CSharpOperationSemantics.ScalarPatternConstant(_factory, constant.Value, constantType, _context.Type(constantType)) != null ||
                CSharpOperationSemantics.IsFloatingPoint(constantType) && constant.Value.ConstantValue.HasValue);
    }

    private IrTerm? TypeTestPattern(IIsPatternOperation operation, IPatternOperation pattern, ITypeSymbol inputType, IrTerm value,
        ref IrBlockId block, int depth)
    {
        if (pattern is INegatedPatternOperation negated)
        {
            return TypeTestPattern(operation, negated.Pattern, inputType, value, ref block, depth + 1) is { } inner
                ? Not(inner) : null;
        }
        if (pattern is IBinaryPatternOperation binary)
        {
            if (TypeTestPattern(operation, binary.LeftPattern, inputType, value, ref block, depth + 1) is not { } left ||
                TypeTestPattern(operation, binary.RightPattern, inputType, value, ref block, depth + 1) is not { } right)
            { return null; }
            return binary.OperatorKind == BinaryOperatorKind.And ? And(left, right) : Or(left, right);
        }
        if (pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
        {
            return inputType.IsValueType ? _factory.Boolean(false)
                : _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type));
        }
        if (pattern is IConstantPatternOperation constant && !CSharpOperationSemantics.IsScalar(pattern.InputType))
        {
            var constantType = constant.Value.Type!;
            if (constant.Value.ConstantValue.Value is string text)
            {
                var isString = RuntimeTest(value, constantType, RuntimeTypeRelations.TestKind.Reference);
                return _factory.Conditional(isString,
                    _factory.Binary(IrBinaryOperator.StringEquals, _factory.Cast(_factory.StringType, value), _factory.String(text)),
                    _factory.Boolean(false));
            }
            var isBox = RuntimeTest(value, constantType, RuntimeTypeRelations.TestKind.Box);
            if (!IsBoxableValue(constantType))
            { return And(isBox, Unknown(operation, block)); }
            var literal = CSharpOperationSemantics.ScalarPatternConstant(_factory, constant.Value, constantType, _context.Type(constantType))!;
            return _factory.Conditional(isBox,
                _factory.Binary(IrBinaryOperator.Equal, BoxRead(value, constantType, _factory.Boolean(true)), literal),
                _factory.Boolean(false));
        }
        var typed = TryExtractTypePattern(pattern, out var matched, out var declared, out _);
        var target = typed ? matched : pattern.InputType;
        var test = EvaluatePatternTypeTest(operation, operation.Value, inputType, target, value, ref block);
        if (test == null)
        { return null; }
        if (declared != null)
        { BindNarrowedPatternLocal(operation, inputType, target, declared, value, test, ref block); }
        if (typed)
        { return test; }
        var narrowed = NarrowPatternValue(operation, inputType, target, value, test, block);
        return BuiltInPattern(pattern, target, narrowed, depth + 1) is { } predicate ? And(test, predicate) : null;
    }
}
