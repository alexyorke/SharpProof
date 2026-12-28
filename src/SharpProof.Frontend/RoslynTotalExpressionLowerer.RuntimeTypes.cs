using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// Runtime types. An allocation of a class, delegate or array, and a box of a
// value, records its object's exact runtime type; type tests, `as`,
// unboxing and downcasts then read it. For any object whose allocation the
// program does not see, the answer stays unknown (see RuntimeTypeRelations).
internal sealed partial class RoslynTotalExpressionLowerer
{
    private static bool IsReferenceInput(ITypeSymbol? type)
    {
        return type is { IsReferenceType: true } && type.TypeKind != TypeKind.Dynamic;
    }

    // A non-ref-like struct whose fields are not modeled by the IR (such as
    // DateTime, JsonElement or a generic struct). Type and declaration patterns
    // test its boxed runtime type and bind an unconstrained value of the struct.
    private static bool IsOpaqueStructPatternTarget(ITypeSymbol? type)
    {
        return type is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
            !IsBoxableValue(type);
    }

    // A value that can be boxed and later unboxed exactly: a scalar (enums
    // included) or a modeled readonly struct.
    private static bool IsBoxableValue(ITypeSymbol? type)
    {
        return type is { IsValueType: true } && CSharpOperationSemantics.ModeledNullableUnderlying(type) == null &&
            (CSharpOperationSemantics.IsScalar(type) || CSharpOperationSemantics.IsModeledStruct(type));
    }

    // The value type a conversion from type boxes, seen through this frame's
    // type-parameter specialization; null when it boxes nothing modeled.
    private ITypeSymbol? BoxedValueType(ITypeSymbol? type)
    {
        var known = type is ITypeParameterSymbol ? _context.KnownValueType(type) : type;
        return IsBoxableValue(known) ? known : null;
    }

    // Whether value passes a test of the given kind against target.
    private IrTerm RuntimeTest(IrTerm value, ITypeSymbol target, RuntimeTypeRelations.TestKind kind)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        var tested = kind == RuntimeTypeRelations.TestKind.Reference ? _context.Type(target) : RuntimeTypeRelations.BoxType(_factory, target, kind);
        RuntimeTypeRelations.RegisterTested(_factory, _context.Compilation, tested, target, kind);
        return _factory.TypeTest(_factory.GetTypeInfo(value.Type).Kind == IrTypeKind.Reference ? value : AsObject(value), tested, exact: false);
    }

    // `x is T`, `x is T t`: T a class, interface, delegate, array or non-ref-like
    // struct type.
    private IrTerm RuntimeTypeIs(IrTerm value, ITypeSymbol target)
    {
        return RuntimeTest(value, target,
            target.IsValueType ? RuntimeTypeRelations.TestKind.Box : RuntimeTypeRelations.TestKind.Reference);
    }

    // The value a box holds, read only where test passed.
    private IrTerm BoxRead(IrTerm box, ITypeSymbol valueType, IrTerm test)
    {
        var type = _context.Type(valueType);
        var read = _factory.PureOpaque(RuntimeTypeRelations.BoxValueField(_factory, type), AsObject(box));
        return _factory.Conditional(test, read, CSharpOperationSemantics.DefaultValue(_factory, type));
    }

    // A fresh object of exactly runtime's type.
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

    // A box of value, of runtime type box(V), seen as operation's type.
    internal TotalBodyValue AllocateBox(IOperation operation, ITypeSymbol valueType, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        valueType = RepositoryParameterGuard.NotNull(valueType, nameof(valueType));
        // A box the compiler may leave out is neither surely allocated nor surely not.
        if (CSharpOperationSemantics.BoxMayBeErased(operation, _context.Compilation))
        { return MayAllocate(operation, operation.Type!, block, "boxing"); }
        var allocated = AllocateRuntime(operation, _context.Type(operation.Type), RuntimeTypeRelations.BoxType(_factory, valueType),
            valueType, true, block);
        _builder!.FieldStore(block, _context.FreshWriteSite(operation), IrWriteRegion.Field, AsObject(allocated.Value),
            RuntimeTypeRelations.BoxValueField(_factory, value.Type), value);
        return allocated;
    }

    // The exact runtime type an allocation for this operation creates, when
    // the operation fixes it.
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
            // Boxing a scalar, an enum or a modeled struct to object, ValueType,
            // Enum or an interface allocates a box holding the value. So does
            // converting a type parameter that this frame specializes to one:
            // its value, even default(T), is boxed, never a null reference.
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsImplicit: true, IsUserDefined: false } } boxing when
                BoxedValueType(boxing.Operand.Type) is { } boxedType && boxing.Type is { IsReferenceType: true } &&
                boxing.Type is not ITypeParameterSymbol:
                {
                    var value = LowerBodyValue(boxing.Operand, block, depth + 1);
                    return value.Classification.IsExact ? AllocateBox(operation, boxedType, value.Value, value.Continuation)
                        : Approximate(operation, value.Continuation, value.Classification.Abstention);
                }
            // `(V)x` and `(V?)x` from a reference: null throws (or is empty for
            // V?), a box that does not unbox to V throws InvalidCastException.
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false } } unboxing when
                IsReferenceInput(unboxing.Operand.Type) &&
                (IsBoxableValue(unboxing.Type) || CSharpOperationSemantics.ModeledNullableUnderlying(unboxing.Type) is { } nullableTarget && IsBoxableValue(nullableTarget)):
                return Unboxing(operation, unboxing, block, depth);
            // `x as T` for a reference T (including string, delegate, array), and `x as V?` / `x as S?`.
            case IConversionOperation { OperatorMethod: null, IsTryCast: true } tryCast when IsReferenceInput(tryCast.Operand.Type) &&
                tryCast.Type is { } asType && (asType.IsReferenceType && asType is not ITypeParameterSymbol &&
                        (asType is not IArrayTypeSymbol || AllowOpaqueCalls &&
                            (CSharpOperationSemantics.IsReferenceDomain(asType) || CSharpOperationSemantics.IsJaggedObjectCast(tryCast))) ||
                    CSharpOperationSemantics.ModeledNullableUnderlying(asType) is { } asValue && IsBoxableValue(asValue) ||
                    AllowOpaqueCalls && CompilerIdentityBridge.GetNullableUnderlyingType(asType) is { } opaqueAsValue &&
                        IsOpaqueStructPatternTarget(opaqueAsValue)):
                return TryCast(operation, tryCast, block, depth);
            case IIsTypeOperation { ValueOperand: var tested, TypeOperand: var typeOperand } isType when
                IsReferenceInput(tested.Type) && TypeTestTarget(typeOperand) is { } matched:
                {
                    var value = LowerBodyValue(tested, block, depth + 1);
                    if (!value.Classification.IsExact)
                    { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
                    var current = value.Continuation;
                    var test = EvaluatePatternTypeTest(operation, tested, tested.Type, matched, value.Value, ref current);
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
            case IIsPatternOperation { Value: var input } pattern when IsReferenceInput(input.Type) && TypePatternCore(pattern.Pattern).Core != null:
                return TypePattern(operation, pattern, input, block, depth);
            case IIsPatternOperation { Value: { Type: ITypeParameterSymbol { IsReferenceType: false, AllowsRefLikeType: false } tp } tpInput } tpPattern
                when AllowOpaqueCalls && !IsSpecialized(tp) &&
                    (TypePatternCore(tpPattern.Pattern).Core != null || tpPattern.Pattern is IBinaryPatternOperation { LeftPattern: IDeclarationPatternOperation }):
                return TypeParameterTypePattern(operation, tpPattern, tpInput, tp, block, depth);
            case IIsPatternOperation { Value: var tested } combined when IsCombinedTypePattern(tested.Type, combined.Pattern):
                return CombinedTypePattern(operation, combined, tested, block, depth);
            case IIsPatternOperation { Value: var propertyInput } property when IsRecursivePatternCandidate(propertyInput.Type, property.Pattern):
                return RecursivePattern(operation, property, propertyInput, block, depth);
            // `x.Equals(o)` on a bool, char or integer: o is a box of exactly
            // that type holding the same value.
            case IInvocationOperation { Instance: { Type: { } receiverType } receiver, TargetMethod: { Name: "Equals", Parameters.Length: 1 } method, Arguments.Length: 1 } equals when
                CSharpOperationSemantics.IsScalar(receiverType) && !CSharpOperationSemantics.IsEnum(receiverType) &&
                method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, receiverType) &&
                (receiver is ILocalReferenceOperation or IParameterReferenceOperation || receiver.ConstantValue.HasValue):
                {
                    // The call keeps the receiver variable's address, so its
                    // value is read after the argument, which may assign it.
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
            // Unboxing to V? needs a box of exactly V: unlike `(V)o`, an enum
            // box does not unbox to its underlying type's nullable.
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

    // `(S)x` and `(S?)x` from a reference to an unmodeled struct S (such as
    // DateTime, Guid, double, decimal, KeyValuePair<K,V> or a user struct).
    // Null throws NullReferenceException for S (and produces an empty value for
    // S?); a non-null reference whose runtime type does not unbox to S throws
    // InvalidCastException. The resulting opaque struct value is unknown.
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

    // Explicit reference downcasts to delegates and arrays, or from delegates,
    // arrays or strings to interfaces/classes. One-dimensional array targets
    // keep nullness and InvalidCast semantics without casting a reference term
    // to a sequence sort.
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
        // Class/interface targets already ran in ReferenceDowncast; arrays and
        // delegates cannot implement IDynamicInterfaceCastable.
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
            // Unboxing to V? needs a box of exactly V: unlike `(V)o`, an enum
            // box does not unbox to its underlying type's nullable.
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

    // A `var x` or `var _` declaration pattern: matches every value, including
    // null, and binds the variable.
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

    // A declaration, type or empty property pattern (`{ }`, which tests for
    // a non-null value of the matched type), possibly under one `not`.
    private static (IPatternOperation? Core, bool Negated) TypePatternCore(IPatternOperation pattern)
    {
        var negated = pattern is INegatedPatternOperation;
        var core = pattern is INegatedPatternOperation not ? not.Pattern : pattern;
        return core is IDeclarationPatternOperation { MatchesNull: false } or ITypePatternOperation or
            IRecursivePatternOperation { DeconstructSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true }
            ? (core, negated) : (null, false);
    }

    private static bool TryExtractTypePattern(IPatternOperation pattern, out ITypeSymbol matched, out ILocalSymbol? declared, out bool negated)
    {
        (var core, negated) = TypePatternCore(pattern);
        matched = core switch
        {
            IDeclarationPatternOperation declaration => declaration.MatchedType!,
            ITypePatternOperation type => type.MatchedType,
            IRecursivePatternOperation recursive => recursive.MatchedType,
            _ => null!
        };
        declared = core switch
        {
            IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
            IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
            _ => null
        };
        return matched != null;
    }

    // `x is T`, `x is T t`, `x is { } t` and their negations over a reference input.
    private TotalBodyValue? TypePattern(IOperation operation, IIsPatternOperation pattern, IOperation input, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!TryExtractTypePattern(pattern.Pattern, out var matched, out var declared, out var negated) ||
            !CanMatchPatternType(input.Type, matched, declared))
        { return null; }
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        var current = value.Continuation;
        var test = EvaluatePatternTypeTest(operation, input, input.Type, matched, value.Value, ref current);
        if (test == null)
        { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
        if (declared != null)
        { BindNarrowedPatternLocal(operation, input.Type, matched, declared, value.Value, test, ref current); }
        return Capture(operation, new(negated ? Not(test) : test, current, FrontendSubsetClassification.Exact));
    }

    // `t is M v`, `t is M v and not string`, `t is not M v`, `t is not M`,
    // and `t is { } v` over an unconstrained or struct-constrained type
    // parameter. Bare positive tests without a
    // declared variable remain with LowerOpaqueTypeTest so Release box-elision
    // precision is preserved.
    private TotalBodyValue? TypeParameterTypePattern(IOperation operation, IIsPatternOperation pattern, IOperation input,
        ITypeParameterSymbol inputType, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var declaration = pattern.Pattern is IBinaryPatternOperation
        {
            OperatorKind: BinaryOperatorKind.And,
            LeftPattern: IDeclarationPatternOperation { MatchesNull: false, DeclaredSymbol: ILocalSymbol } left,
            RightPattern: INegatedPatternOperation { Pattern: ITypePatternOperation { MatchedType.SpecialType: SpecialType.System_String } }
        } ? left : null;
        var tested = declaration ?? pattern.Pattern;
        var (core, _) = TypePatternCore(tested);
        if (!TryExtractTypePattern(tested, out var matched, out var declared, out var negated) ||
            declared == null && !negated && core is not IRecursivePatternOperation ||
            !CanMatchPatternType(inputType, matched, declared))
        { return null; }
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        var current = value.Continuation;
        AllocationMayHappen(operation, current, "type-test-boxing");
        if (AsksObject(input, inputType, matched))
        { current = AskObject(operation, value.Value, current); }
        IrTerm test = Unknown(operation, current);
        // The string test cannot invoke user code. Bind the local only on
        // the full match, even when the first type test succeeded.
        if (declaration != null)
        { test = And(test, Not(Unknown(operation, current))); }
        if (declared != null)
        {
            var type = _context.Type(matched);
            var site = _context.Site(operation);
            var matchedBlock = _builder!.CreateBlock("pattern:matched");
            var missedBlock = _builder.CreateBlock("pattern:missed");
            var joinBlock = _builder.CreateBlock("pattern:join");
            _builder.Branch(current, site, test, matchedBlock, missedBlock);
            IrTerm bound = _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence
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
        return Capture(operation, new(negated ? Not(test) : test, current, FrontendSubsetClassification.Exact));
    }

    // C# lets the variable be read only where the test passed, so giving it the
    // type's default elsewhere is unobservable and keeps it defined on every path
    // without executing an approximation havoc when the test fails.
    private void BindNarrowedPatternLocal(IOperation operation, ITypeSymbol? inputType, ITypeSymbol matched, ILocalSymbol declared,
        IrTerm value, IrTerm test, ref IrBlockId current)
    {
        var type = _context.Type(matched);
        if (matched is ITypeParameterSymbol || IsOpaqueStructPatternTarget(matched) ||
            _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence && value.Type != type)
        {
            var site = _context.Site(operation);
            var matchedBlock = _builder!.CreateBlock("pattern:matched");
            var missedBlock = _builder.CreateBlock("pattern:missed");
            var joinBlock = _builder.CreateBlock("pattern:join");
            _builder.Branch(current, site, test, matchedBlock, missedBlock);
            var bound = _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence
                ? NonNullSequence(operation, type, matchedBlock)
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
            // An object is not bridged to an array value without opaque-call approximation.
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
        if (matched.IsReferenceType)
        {
            var bridged = value.Type == type && SymbolEqualityComparer.Default.Equals(inputType, matched)
                ? value : _context.BridgeValue(value, type);
            return _factory.Conditional(test, bridged, _factory.Null(type));
        }
        return BoxRead(value, matched, test);
    }

    // Whether a value of the static type inputType is an instance of matched. A
    // value that already converts to the matched type by identity or an
    // implicit reference conversion matches exactly when it is not null.
    private IrTerm TypeTest(IrTerm value, ITypeSymbol? inputType, ITypeSymbol matched)
    {
        return inputType != null && _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
            csharp.ClassifyConversion(inputType, matched) is { IsImplicit: true } conversion && (conversion.IsIdentity || conversion.IsReference)
            ? _factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type))
            // The matched type is a reference or boxable value type, which has a test.
            : RuntimeTypeIs(value, matched);
    }

    // A reference tested against V? must be a box of exactly V. A nullable
    // without a value boxes to null, which fails the test.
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

    // Whether pattern is a type/null/constant pattern (or their `and`/`or`/`not`
    // combination) with no variable: `x is A or B`, `x is not (A or B)`,
    // `x is null or A`, `o is true`, `o is "text"`, `o is not false`.
    private bool IsCombinedTypePattern(ITypeSymbol? inputType, IPatternOperation pattern)
    {
        var reference = IsReferenceInput(inputType);
        if (!reference && !IsOpenPatternParameter(inputType))
        { return false; }
        var allowConstants = reference && AllowOpaqueCalls && inputType?.SpecialType != SpecialType.System_String;
        var hasSpecial = false;
        var shapeOk = pattern is IBinaryPatternOperation or INegatedPatternOperation { Pattern: IBinaryPatternOperation } ||
            allowConstants && pattern is IConstantPatternOperation or INegatedPatternOperation { Pattern: IConstantPatternOperation };
        return shapeOk && IsTypeTestPattern(pattern, 0, allowConstants, ref hasSpecial) && hasSpecial;
    }

    private bool IsTypeTestPattern(IPatternOperation pattern, int depth, bool allowConstants, ref bool hasSpecial)
    {
        if (depth >= 256)
        { return false; }
        switch (pattern)
        {
            case INegatedPatternOperation negated:
                return IsTypeTestPattern(negated.Pattern, depth + 1, allowConstants, ref hasSpecial);
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } binary:
                return IsTypeTestPattern(binary.LeftPattern, depth + 1, allowConstants, ref hasSpecial) &&
                    IsTypeTestPattern(binary.RightPattern, depth + 1, allowConstants, ref hasSpecial);
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                return true;
            case IConstantPatternOperation constant when allowConstants && IsReferenceConstantPattern(constant):
                hasSpecial = true;
                return true;
            case ITypePatternOperation { MatchedType: { } matched } when matched is ITypeParameterSymbol
                ? IsOpenPatternParameter(matched)
                : matched.TypeKind != TypeKind.Dynamic && (matched.IsReferenceType || IsBoxableValue(matched) || IsOpaqueStructPatternTarget(matched)):
                hasSpecial = true;
                return true;
            default:
                return false;
        }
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

    // Every test reads the same input, even when a dynamic interface check
    // can run user code. A value-type instantiation can require a box.
    private TotalBodyValue CombinedTypePattern(IOperation operation, IIsPatternOperation pattern, IOperation input, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        if (PatternAsksObject(pattern.Pattern, input.Type))
        {
            if (!AllowOpaqueCalls)
            { return Approximate(operation, value.Continuation, FrontendAbstention.UnsupportedOperationKind); }
            value = Capture(input, value);
        }
        var current = value.Continuation;
        if (input.Type is ITypeParameterSymbol { IsReferenceType: false })
        { AllocationMayHappen(operation, current, "type-test-boxing"); }
        var test = TypeTestPattern(operation, pattern.Pattern, input.Type, value.Value, ref current);
        return Capture(operation, new(test, current, FrontendSubsetClassification.Exact));
    }

    private bool PatternAsksObject(IPatternOperation pattern, ITypeSymbol? inputType)
    {
        return pattern switch
        {
            INegatedPatternOperation negated => PatternAsksObject(negated.Pattern, inputType),
            IBinaryPatternOperation binary => PatternAsksObject(binary.LeftPattern, inputType) || PatternAsksObject(binary.RightPattern, inputType),
            ITypePatternOperation type => AsksObject(null, inputType, type.MatchedType),
            _ => false
        };
    }

    private IrTerm TypeTestPattern(IOperation operation, IPatternOperation pattern, ITypeSymbol? inputType, IrTerm value, ref IrBlockId block)
    {
        switch (pattern)
        {
            case INegatedPatternOperation negated:
                return Not(TypeTestPattern(operation, negated.Pattern, inputType, value, ref block));
            case IBinaryPatternOperation binary:
                var left = TypeTestPattern(operation, binary.LeftPattern, inputType, value, ref block);
                var right = TypeTestPattern(operation, binary.RightPattern, inputType, value, ref block);
                return binary.OperatorKind == BinaryOperatorKind.And ? And(left, right) : Or(left, right);
            case ITypePatternOperation type:
                if (inputType is ITypeParameterSymbol { IsReferenceType: false })
                {
                    if (AsksObject(null, inputType, type.MatchedType))
                    { block = AskObject(operation, value, block); }
                    var match = Unknown(operation, block);
                    return inputType.IsValueType ? match
                        : And(_factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), match);
                }
                return EvaluatePatternTypeTest(operation, null, inputType, type.MatchedType, value, ref block)!;
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: string text }, Value.Type: { } stringType }:
                {
                    var isString = RuntimeTest(value, stringType, RuntimeTypeRelations.TestKind.Reference);
                    return _factory.Conditional(isString,
                        _factory.Binary(IrBinaryOperator.StringEquals, _factory.Cast(_factory.StringType, value), _factory.String(text)),
                        _factory.Boolean(false));
                }
            case IConstantPatternOperation { Value.ConstantValue.Value: not null } constant:
                {
                    var constantType = constant.Value.Type!;
                    var isBox = RuntimeTest(value, constantType, RuntimeTypeRelations.TestKind.Box);
                    if (IsBoxableValue(constantType))
                    {
                        var literal = CSharpOperationSemantics.ScalarPatternConstant(_factory, constant.Value, constantType, _context.Type(constantType))!;
                        return _factory.Conditional(isBox,
                            _factory.Binary(IrBinaryOperator.Equal, BoxRead(value, constantType, _factory.Boolean(true)), literal),
                            _factory.Boolean(false));
                    }
                    return And(isBox, Unknown(operation, block));
                }
            default:
                return inputType is ITypeParameterSymbol { IsValueType: true }
                    ? _factory.Boolean(false)
                    : _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type));
        }
    }
}
