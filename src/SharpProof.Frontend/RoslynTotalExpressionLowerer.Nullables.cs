using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // An omitted optional argument of a struct or type-parameter type takes its
    // type's default, which lowers as an explicit `default(T)` does. Roslyn
    // gives that default no constant value.
    internal static bool IsOmittedOpaqueDefault(IArgumentOperation argument)
    {
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        return argument.ArgumentKind == ArgumentKind.DefaultValue && argument.Value is IDefaultValueOperation &&
            IsOpaqueDomain(argument.Value.Type);
    }

    // Nullable<T> over a scalar (bool, an integer or an enum) or a modeled
    // readonly struct. A T? value is modeled as a reference to an immutable
    // object holding the value, and null stands for "no value": every
    // reference of the type is a valid T?. Reads are guarded, boxing is not
    // modeled, and C# has no reference comparison of T? values, so object
    // identity is never observed.
    internal static ITypeSymbol? ModeledNullableUnderlying(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol
        {
            OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1
        } named && named.TypeArguments[0] is var underlying && (IsScalar(underlying) || IsModeledStruct(underlying)) ? underlying : null;
    }

    // An integer (not an enum) underlying type, on which lifted arithmetic is modeled.
    internal static bool IsLiftedArithmeticType(ITypeSymbol? type)
    {
        return type != null && !IsEnum(type) && type.SpecialType != SpecialType.System_Boolean && IsScalar(type);
    }
}

// A T? operand as the two facts the C# rules consult: whether it has a value
// and that value (the underlying default when it has none).
internal sealed class NullableParts(IrTerm hasValue, IrTerm value)
{
    internal IrTerm HasValue { get; } = hasValue ?? throw new System.ArgumentNullException(nameof(hasValue));
    internal IrTerm Value { get; } = value ?? throw new System.ArgumentNullException(nameof(value));
}

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrMemberId NullableValueField(ITypeSymbol nullable)
    {
        nullable = RepositoryParameterGuard.NotNull(nullable, nameof(nullable));
        var type = _context.Type(nullable);
        var value = _context.Type(CSharpOperationSemantics.ModeledNullableUnderlying(nullable));
        var identity = _factory.InternExternalIdentity(("nullable-value", type), EqualityComparer<(string, IrTypeId)>.Default);
        return _factory.GetOrCreateMember(identity, _factory.ObjectType,
            IrFieldSites.Prefix + "nullable:" + CompilerIdentityBridge.CreateTypeDisplay(nullable), value, false);
    }

    private NullableParts ReferenceParts(ITypeSymbol nullable, IrTerm reference)
    {
        nullable = RepositoryParameterGuard.NotNull(nullable, nameof(nullable));
        reference = RepositoryParameterGuard.NotNull(reference, nameof(reference));
        var isNull = _factory.Binary(IrBinaryOperator.Equal, reference, _factory.Null(reference.Type));
        var read = _factory.PureOpaque(NullableValueField(nullable), AsObject(reference));
        return new(Not(isNull), _factory.Conditional(isNull, CSharpOperationSemantics.DefaultValue(_factory, read.Type), read));
    }

    // `T -> T?` or `S? -> T?`, possibly converting an integer (or enum in an opaque body) on the way.
    private bool IsNullableConversion(IConversionOperation conversion, out ITypeSymbol target, bool allowEnums = false)
    {
        target = null!;
        if (conversion is not { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsNullable: true, IsUserDefined: false } } ||
            CSharpOperationSemantics.ModeledNullableUnderlying(conversion.Type) is not { } underlying ||
            (CSharpOperationSemantics.ModeledNullableUnderlying(conversion.Operand.Type) ?? conversion.Operand.Type) is not { } source ||
            !CanCarry(source, underlying, allowEnums) ||
            !SymbolEqualityComparer.Default.Equals(source, underlying) && ConversionChecked(conversion) == null)
        { return false; }
        target = underlying;
        return true;
    }

    // Roslyn reports IsChecked as false for nullable conversions, so the
    // context is read from the syntax, as for enum conversions.
    private bool? ConversionChecked(IConversionOperation conversion)
    {
        return CSharpOperationSemantics.CheckedContext(conversion, _context.Compilation?.Options.CheckOverflow);
    }

    // Decided from types alone, before any operand is lowered.
    private static bool CanCarry(ITypeSymbol source, ITypeSymbol target, bool allowEnums = false)
    {
        return SymbolEqualityComparer.Default.Equals(source, target) ||
            (CSharpOperationSemantics.IsLiftedArithmeticType(source) || allowEnums && CSharpOperationSemantics.IsEnum(source)) &&
            (CSharpOperationSemantics.IsLiftedArithmeticType(target) || allowEnums && CSharpOperationSemantics.IsEnum(target));
    }

    // `null` or `default` reaching a T? through built-in conversions only:
    // a user-defined conversion such as `operator S?(string)` runs code and
    // may return a value.
    private static bool IsNullLiteral(IOperation operation)
    {
        return operation is IDefaultValueOperation ||
            operation is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } ||
            operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false } } conversion &&
                conversion.Operand.ConstantValue is { HasValue: true, Value: null } && IsNullLiteral(conversion.Operand);
    }

    // The operand of a conversion to its own type, which keeps the value.
    private static IOperation? IdentityOperand(IOperation operation)
    {
        return operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { IsImplicit: true, IsUserDefined: false } } identity &&
            SymbolEqualityComparer.Default.Equals(identity.Operand.Type, identity.Type)
            ? identity.Operand : null;
    }

    // The value a nullable conversion carries over: the operand itself, or an
    // integer conversion of it, which in a checked context faults on overflow.
    // hasValue guards the faults: an empty operand converts to an empty T?.
    private TotalScalarRule? CarriedValue(IConversionOperation conversion, ITypeSymbol source, ITypeSymbol target, IrTerm value, IrTerm hasValue)
    {
        if (SymbolEqualityComparer.Default.Equals(source, target))
        { return new(value, [], FrontendSubsetClassification.Exact); }
        // IsNullableConversion admits another pair only between integers with a known overflow context.
        var rule = CSharpOperationSemantics.ConvertInteger(_factory, value, _context.Type(target), ConversionChecked(conversion)!.Value);
        return rule.Classification.IsExact
            ? new(rule.Value, [.. rule.Throws.Select(fault => new TotalThrow(fault.Kind, And(hasValue, fault.Condition)))], FrontendSubsetClassification.Exact)
            : null;
    }

    // ---- Body ----

    private (NullableParts Parts, TotalBodyValue Lowered)? BodyParts(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var underlying = CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type);
        var identity = IdentityOperand(operation);
        if (underlying == null || identity != null)
        { return underlying == null ? null : BodyParts(identity!, block, depth + 1); }
        var none = new NullableParts(_factory.Boolean(false), CSharpOperationSemantics.DefaultValue(_factory, _context.Type(underlying)));
        if (IsNullLiteral(operation))
        { return (none, new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact)); }
        if (operation is IConversionOperation conversion && IsNullableConversion(conversion, out var target, AllowOpaqueCalls))
        {
            if (CSharpOperationSemantics.ModeledNullableUnderlying(conversion.Operand.Type) is { } liftedSource)
            {
                var lifted = BodyParts(conversion.Operand, block, depth + 1);
                if (lifted is not { } inner || !inner.Lowered.Classification.IsExact ||
                    CarriedValue(conversion, liftedSource, target, inner.Parts.Value, inner.Parts.HasValue) is not { } widened)
                { return lifted is { } failed && !failed.Lowered.Classification.IsExact ? failed : null; }
                var checkedLifted = ApplyRule(conversion, widened, inner.Lowered.Continuation);
                return (new(inner.Parts.HasValue, checkedLifted.Value), checkedLifted);
            }
            var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
            // IsNullableConversion requires a typed operand.
            var carried = operand.Classification.IsExact
                ? CarriedValue(conversion, conversion.Operand.Type!, target, operand.Value, _factory.Boolean(true))
                : null;
            if (carried is not { } admitted)
            {
                return operand.Classification.IsExact ? null : (none, operand);
            }
            var checkedOperand = ApplyRule(conversion, admitted, operand.Continuation);
            return (new(_factory.Boolean(true), checkedOperand.Value), checkedOperand);
        }
        var reference = LowerBodyValue(operation, block, depth + 1);
        return (reference.Classification.IsExact ? ReferenceParts(operation.Type!, reference.Value) : none, reference);
    }

    // A fresh T? object holding value.
    private TotalBodyValue WrapNullable(IOperation operation, ITypeSymbol nullable, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var type = _context.Type(nullable);
        _factory.RegisterValueStructType(type);
        var target = _context.Temporary(type);
        _builder!.Allocate(block, _context.Site(operation), type, target);
        _builder.FieldStore(block, _context.FreshWriteSite(operation), IrWriteRegion.Field, AsObject(_factory.Variable(target)),
            NullableValueField(nullable), value);
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    // The T? whose value, when hasValue holds, compute produces in its block.
    private TotalBodyValue MaterializeNullable(IOperation operation, ITypeSymbol nullable, IrTerm hasValue,
        Func<IrBlockId, TotalBodyValue> compute, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        compute = RepositoryParameterGuard.NotNull(compute, nameof(compute));
        var type = _context.Type(nullable);
        if (hasValue is IrBooleanTerm { Value: false })
        { return new(_factory.Null(type), block, FrontendSubsetClassification.Exact); }
        if (hasValue is IrBooleanTerm { Value: true })
        {
            var value = compute(block);
            return value.Classification.IsExact ? Capture(operation, WrapNullable(operation, nullable, value.Value, value.Continuation)) : value;
        }
        var site = _context.Site(operation);
        var result = _context.Temporary(type);
        var present = _builder!.CreateBlock("nullable:value");
        var absent = _builder.CreateBlock("nullable:null");
        var join = _builder.CreateBlock("nullable:join");
        _builder.Branch(block, site, hasValue, present, absent);
        var computed = compute(present);
        var wrapped = WrapNullable(operation, nullable, computed.Value, computed.Continuation);
        _builder.Assign(wrapped.Continuation, site, result, wrapped.Value);
        _builder.Goto(wrapped.Continuation, site, join);
        _builder.Assign(absent, site, result, _factory.Null(type));
        _builder.Goto(absent, site, join);
        return new(_factory.Variable(result), join, computed.Classification);
    }

    // `x.Value` or `(T)x`: without a value the getter builds an
    // InvalidOperationException, whose message comes from runtime resources,
    // and throws it.
    private TotalBodyValue RequireNullableValue(IOperation operation, ITypeSymbol nullable, NullableParts parts, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        // A Nullable<T> without a Value getter is not one this can model.
        var present = parts.HasValue is IrBooleanTerm { Value: true };
        var getter = nullable.GetMembers("Value").OfType<IPropertySymbol>().FirstOrDefault()?.GetMethod;
        if (present || getter == null)
        {
            return present ? Capture(operation, new(parts.Value, block, FrontendSubsetClassification.Exact))
                : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
        var site = _context.Site(operation);
        var absent = _builder!.CreateBlock("nullable:no-value");
        var held = _builder.CreateBlock("nullable:value");
        _builder.Branch(block, site, parts.HasValue, held, absent);
        // A call skeleton holds source calls only, as for exception constructors.
        var fault = ShadowCallSkeleton ? absent : EmitOpaqueCall(operation, getter, [], absent, null, IrOpaqueCallEffects.All).Continuation;
        _builder.Throw(fault, site, IrExceptionKind.Unknown, ExceptionTarget?.Invoke(IrExceptionKind.Unknown, site) ?? _exceptionalExit);
        return Capture(operation, new(parts.Value, held, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue UnknownNullableResult(IOperation operation, IOperation input, IrBlockId block, int depth)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        input = RepositoryParameterGuard.NotNull(input, nameof(input));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = LowerBodyValue(input, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
        var result = _context.Temporary(_context.Type(operation.Type));
        _builder!.Havoc(operand.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, result);
        return new(_factory.Variable(result), operand.Continuation, FrontendSubsetClassification.Exact);
    }

    // `x is T v`, `x is { } v`, and their top-level negations (`x is not { } v`,
    // `x is not T v`) bind v to the value; unmatched, v keeps T's default, which
    // is the value read then. A closure's copy of the variable would not see the store.
    private TotalBodyValue NullablePatternValue(IOperation operation, IIsPatternOperation isPattern, ITypeSymbol nullable, ITypeSymbol underlying,
        NullableParts parts, IrBlockId current, int depth)
    {
        var negated = isPattern.Pattern is INegatedPatternOperation;
        var core = isPattern.Pattern is INegatedPatternOperation not ? not.Pattern : isPattern.Pattern;
        var declared = core switch
        {
            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol as ILocalSymbol,
            IRecursivePatternOperation recursive => recursive.DeclaredSymbol as ILocalSymbol,
            _ => null
        };
        var canBind = declared == null || declared.RefKind == RefKind.None &&
            RootClosure?.Captures.Contains(declared, SymbolEqualityComparer.Default) != true;
        if (canBind && core is IRecursivePatternOperation propertyPattern && IsRecursivePatternCandidate(underlying, propertyPattern))
        {
            return CompleteRecursivePattern(operation, isPattern, propertyPattern, null, underlying, parts.Value, current, depth, parts.HasValue);
        }
        var inner = NullablePattern(core, nullable, underlying, parts, depth + 1, top: true);
        var matched = inner == null ? null : negated ? Not(inner) : inner;
        if (matched == null || !canBind)
        { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
        if (declared != null)
        {
            var mutation = _builder!.Assign(current, _context.Site(operation), _context.Variable(declared), parts.Value);
            _builder.Write(current, mutation.Operation, IrWriteRegion.Local);
        }
        return Capture(operation, new(matched, current, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue UnknownNullablePattern(IOperation operation, IIsPatternOperation pattern, IOperation input, INamedTypeSymbol nullable,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = LowerBodyValue(input, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
        var parts = UnknownNullableParts(operation, nullable.TypeArguments[0], operand.Continuation);
        return NullablePatternValue(operation, pattern, nullable, nullable.TypeArguments[0], parts, operand.Continuation, depth);
    }

    private NullableParts UnknownNullableParts(IOperation operation, ITypeSymbol underlying, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var hasValue = _context.Temporary(_factory.BooleanType);
        var value = _context.Temporary(_context.Type(underlying));
        // One approximated temporary for each fact, as the compiler artifact admits.
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, hasValue);
        _builder.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(hasValue), _factory.Variable(value));
    }

    // NullableBody sees every operation, so it captures nothing: a lambda over its
    // parameters would allocate their closure on each call, whatever the operation.
    private TotalBodyValue? NullableBody(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        switch (operation)
        {
            case IConversionOperation
            {
                IsTryCast: false,
                Conversion: { Exists: true, IsUserDefined: true },
                Type.IsReferenceType: true,
                OperatorMethod:
                {
                    MethodKind: MethodKind.Conversion,
                    IsStatic: true,
                    IsVirtual: false,
                    IsAbstract: false,
                    ReturnsByRef: false,
                    ReturnsByRefReadonly: false,
                    Parameters.Length: 1
                } method
            } conversion when AllowOpaqueCalls && !ShadowCallSkeleton &&
                CompilerIdentityBridge.GetNullableUnderlyingType(conversion.Operand.Type) is { } source &&
                method.Parameters[0].RefKind == RefKind.None && CSharpOperationSemantics.IsValueDomain(source) &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, source) &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, conversion.Type):
                return LiftedReferenceConversion(conversion, method, source, block, depth);
            // A conversion to its own type, such as the one a target-typed `?:` puts over
            // its flow capture, keeps the value.
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { IsImplicit: true, IsUserDefined: false } } identity when
                (CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type) is { } ||
                    AllowOpaqueCalls && identity.Operand is IObjectCreationOperation &&
                    CompilerIdentityBridge.GetNullableUnderlyingType(operation.Type) != null) &&
                SymbolEqualityComparer.Default.Equals(identity.Operand.Type, identity.Type):
                return LowerBodyValue(identity.Operand, block, depth + 1);
            case IObjectCreationOperation { Constructor.ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } creation when
                creation.Initializer is not { Initializers.IsEmpty: false } &&
                CompilerIdentityBridge.GetNullableUnderlyingType(creation.Type) is { } element:
                return CreateNullable(creation, element, block, depth);
            // In `int? n = new();` Roslyn reports a target-typed conversion
            // from a default int. The result is a present zero.
            case IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { IsImplicit: true, IsUserDefined: false },
                Operand: IObjectCreationOperation { Arguments.IsEmpty: true, Constructor.IsImplicitlyDeclared: true, Initializer: null, Type: { } scalar }
            } when CSharpOperationSemantics.IsScalar(scalar) &&
                SymbolEqualityComparer.Default.Equals(scalar, CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type)):
                return WrapNullable(operation, operation.Type!, CSharpOperationSemantics.DefaultValue(_factory, _context.Type(scalar)), block);
            case IDefaultValueOperation or IConversionOperation when
                CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type) is { } && IsNullLiteral(operation):
                return new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact);
            case IConversionOperation when AllowOpaqueCalls &&
                CompilerIdentityBridge.GetNullableUnderlyingType(operation.Type) != null &&
                CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type) == null &&
                IsNullLiteral(operation):
                return new(Unknown(operation, block, _context.Type(operation.Type)), block, FrontendSubsetClassification.Exact);
            case IConversionOperation conversion when CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type) is { } &&
                IsNullableConversion(conversion, out _, AllowOpaqueCalls):
                {
                    var lowered = BodyParts(operation, block, depth);
                    if (lowered is not { Lowered.Classification.IsExact: true } converted)
                    { return lowered is { } failed ? Approximate(operation, failed.Lowered.Continuation, failed.Lowered.Classification.Abstention) : null; }
                    var parts = converted.Parts;
                    return MaterializeNullable(operation, operation.Type!, parts.HasValue,
                        current => new(parts.Value, current, FrontendSubsetClassification.Exact), converted.Lowered.Continuation);
                }
            // Wrapping a struct in its own nullable type (implicit or explicit) runs no user code.
            // Evaluate the operand once, even when the value is opaque.
            case IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsNullable: true, IsUserDefined: false },
                Type: INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable,
                Operand.Type: INamedTypeSymbol { TypeKind: TypeKind.Struct } source
            } wrap when AllowOpaqueCalls && CSharpOperationSemantics.ModeledNullableUnderlying(nullable) == null &&
                SymbolEqualityComparer.Default.Equals(source, nullable.TypeArguments[0]):
                return UnknownNullableResult(operation, wrap.Operand, block, depth);
            // `(T)x` unwraps, then converts an integer (or enum in an opaque body) value as `(U)x.Value` would.
            case IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsNullable: true, IsUserDefined: false }
            } unwrap when CSharpOperationSemantics.ModeledNullableUnderlying(unwrap.Operand.Type) is { } underlying &&
                unwrap.Type is { } unwrapped && CSharpOperationSemantics.ModeledNullableUnderlying(unwrapped) == null &&
                CanCarry(underlying, unwrapped, AllowOpaqueCalls) &&
                (SymbolEqualityComparer.Default.Equals(underlying, unwrapped) || ConversionChecked(unwrap) != null):
                return UnwrapNullable(operation, unwrap, underlying, unwrapped, block, depth);
            case IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsNullable: true, IsUserDefined: false }
            } opaqueNullableConversion when AllowOpaqueCalls &&
                OpaqueNullableConversion(opaqueNullableConversion, block, depth) is { } convertedOpaqueNullable:
                return convertedOpaqueNullable;
            // The `??=` null test on a T? is a call of the HasValue getter, not a property read.
            case IInvocationOperation { Instance: { } hasValueInstance, TargetMethod.Name: "get_HasValue", Arguments.Length: 0 } hasValueCall when
                hasValueCall.TargetMethod.ContainingType?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
                CSharpOperationSemantics.ModeledNullableUnderlying(hasValueInstance.Type) is { }:
                return NullableHasValue(operation, hasValueInstance, block, depth);
            case IPropertyReferenceOperation { Instance: { } instance, Property.Name: "HasValue" or "Value" } property when
                CSharpOperationSemantics.ModeledNullableUnderlying(instance.Type) is { }:
                return NullableProperty(operation, property, instance, block, depth);
            case IPropertyReferenceOperation { Instance: { } instance, Property.Name: "Value" } when AllowOpaqueCalls &&
                CompilerIdentityBridge.GetNullableUnderlyingType(instance.Type) is { SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } native:
                {
                    var operand = LowerBodyValue(instance, block, depth + 1);
                    if (!operand.Classification.IsExact)
                    { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
                    var parts = UnknownNullableParts(operation, native, operand.Continuation);
                    return RequireNullableValue(operation, instance.Type!, parts, operand.Continuation);
                }
            case IInvocationOperation { Instance: { } instance, TargetMethod.Name: "GetValueOrDefault" } invocation when
                CSharpOperationSemantics.ModeledNullableUnderlying(instance.Type) is { } && invocation.Arguments.Length <= 1:
                return NullableValueOrDefault(operation, invocation, instance, block, depth);
            // Roslyn's null test for `??` and `?.` runs no code.
            case IIsNullOperation { Operand: var tested } when CSharpOperationSemantics.ModeledNullableUnderlying(tested.Type) is { }:
                return NullableIsNull(operation, tested, block, depth);
            // For any other nullable struct the operand still runs once.
            // Either branch may run, including a fallback with effects.
            case IIsNullOperation { Operand: { Type: INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } } opaque }
                when AllowOpaqueCalls:
                return UnknownNullableResult(operation, opaque, block, depth);
            case IIsPatternOperation { Value: var input } isPattern when CSharpOperationSemantics.ModeledNullableUnderlying(input.Type) is { } underlying:
                return NullableIsPattern(operation, isPattern, input, underlying, block, depth);
            // Any other nullable struct has no modeled parts: whether it has a value, and the value a pattern binds, are
            // unknown, and the input still runs once.
            case IIsPatternOperation { Value: { Type: INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } unknownNullable } unknownInput } unknownPattern
                when AllowOpaqueCalls && CSharpOperationSemantics.ModeledNullableUnderlying(unknownNullable) == null:
                return UnknownNullablePattern(operation, unknownPattern, unknownInput, unknownNullable, block, depth);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, Type.SpecialType: SpecialType.System_Boolean } nullCheck
                when (nullCheck.IsLifted || nullCheck.OperatorMethod == null && AllowOpaqueCalls &&
                        CSharpOperationSemantics.ModeledNullableUnderlying(nullCheck.LeftOperand.Type) == null &&
                        CSharpOperationSemantics.ModeledNullableUnderlying(nullCheck.RightOperand.Type) == null) &&
                    (IsNullLiteral(nullCheck.LeftOperand) || IsNullLiteral(nullCheck.RightOperand)):
                return LiftedNullCheck(nullCheck, block, depth);
            case IBinaryOperation { IsLifted: true, OperatorMethod: null } binary:
                return LiftedBinary(binary, block, depth);
            case IBinaryOperation { IsLifted: true, OperatorMethod: { } liftedOperator } liftedBinary when AllowOpaqueCalls:
                return EmitLiftedMetadataOperator(liftedBinary, liftedOperator, [liftedBinary.LeftOperand, liftedBinary.RightOperand], block, depth);
            case IUnaryOperation { IsLifted: true, OperatorMethod: null } unary:
                return LiftedUnary(unary, block, depth);
            case IUnaryOperation { IsLifted: true, OperatorMethod: { } liftedUnaryOperator } liftedUnary when AllowOpaqueCalls:
                return EmitLiftedMetadataOperator(liftedUnary, liftedUnaryOperator, [liftedUnary.Operand], block, depth);
            // `n++`, `--n`: an empty variable stays empty.
            case IIncrementOrDecrementOperation increment when IsLiftedIncrement(increment):
                return LiftedIncrement(operation, increment, block, depth);
            // `n += x`: the target is read, then x is evaluated, then the lifted operator applies.
            case ICompoundAssignmentOperation { IsLifted: true, OperatorMethod: null } compound when
                CSharpOperationSemantics.ModeledNullableUnderlying(compound.Target.Type) is { } targetType &&
                CSharpOperationSemantics.ModeledNullableUnderlying(compound.Value.Type) is { } valueType &&
                (!compound.InConversion.Exists || compound.InConversion.IsIdentity) &&
                (!compound.OutConversion.Exists || compound.OutConversion.IsIdentity) &&
                LiftedShape(compound.OperatorKind, targetType, valueType, targetType) != LiftedKind.None:
                return LiftedStore(operation, compound.Target, compound, block, depth, null, returnsOld: false);
            case IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false }, Type.SpecialType: SpecialType.System_Object } boxing when
                CSharpOperationSemantics.ModeledNullableUnderlying(boxing.Operand.Type) is { } boxed && IsBoxableValue(boxed):
                return BoxedNullable(operation, boxing.Operand, boxed, block, depth);
            case IInvocationOperation { Instance: { } instance, Arguments.Length: <= 1 } member when
                CSharpOperationSemantics.ModeledNullableUnderlying(instance.Type) is { } underlying && CSharpOperationSemantics.IsScalar(underlying) &&
                member.TargetMethod.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
                NullableMember(member, underlying) is { } shape:
                return WithParts(operation, instance, block, depth, shape);
            default:
                return null;
        }
    }

    // The parameterless form has no value. The single-argument constructor
    // evaluates its argument once, including any conversion to T, and wraps
    // that value without running a user constructor on Nullable<T>.
    private TotalBodyValue? CreateNullable(IObjectCreationOperation creation, ITypeSymbol element, IrBlockId block, int depth)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var modeled = CSharpOperationSemantics.ModeledNullableUnderlying(creation.Type) != null;
        var empty = creation.Arguments.IsEmpty && creation.Constructor is { IsImplicitlyDeclared: true, Parameters.IsEmpty: true };
        if (!modeled && !AllowOpaqueCalls || !empty &&
            (creation.Arguments.Length != 1 ||
                creation.Arguments[0] is not { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None } argument ||
                !SymbolEqualityComparer.Default.Equals(argument.Value.Type, element)))
        { return null; }
        if (empty)
        {
            var type = _context.Type(creation.Type);
            return new(modeled ? _factory.Null(type) : Unknown(creation, block, type), block, FrontendSubsetClassification.Exact);
        }
        var operand = creation.Arguments[0].Value;
        if (!modeled)
        { return UnknownNullableResult(creation, operand, block, depth); }
        var value = LowerBodyValue(operand, block, depth + 1);
        return value.Classification.IsExact
            ? WrapNullable(creation, creation.Type!, value.Value, value.Continuation)
            : Approximate(creation, value.Continuation, value.Classification.Abstention);
    }

    private TotalBodyValue? UnwrapNullable(IOperation operation, IConversionOperation unwrap, ITypeSymbol underlying, ITypeSymbol unwrapped,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, unwrap.Operand, block, depth, (parts, current) =>
        {
            var value = RequireNullableValue(operation, unwrap.Operand.Type!, parts, current);
            return SymbolEqualityComparer.Default.Equals(underlying, unwrapped) || !value.Classification.IsExact ? value
                : ApplyRule(operation, CSharpOperationSemantics.ConvertInteger(_factory, value.Value, _context.Type(unwrapped), ConversionChecked(unwrap)!.Value),
                    value.Continuation);
        });
    }

    private TotalBodyValue? NullableHasValue(IOperation operation, IOperation instance, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, instance, block, depth, (parts, current) =>
            Capture(operation, new(parts.HasValue, current, FrontendSubsetClassification.Exact)));
    }

    private TotalBodyValue? NullableProperty(IOperation operation, IPropertyReferenceOperation property, IOperation instance, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, instance, block, depth, (parts, current) => property.Property.Name == "HasValue"
            ? Capture(operation, new(parts.HasValue, current, FrontendSubsetClassification.Exact))
            : RequireNullableValue(operation, instance.Type!, parts, current));
    }

    private TotalBodyValue? NullableValueOrDefault(IOperation operation, IInvocationOperation invocation, IOperation instance, IrBlockId block,
        int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, instance, block, depth, (parts, current) =>
        {
            if (invocation.Arguments.IsEmpty)
            { return Capture(operation, new(parts.Value, current, FrontendSubsetClassification.Exact)); }
            var fallback = LowerBodyValue(invocation.Arguments[0].Value, current, depth + 1);
            if (!fallback.Classification.IsExact)
            { return Approximate(operation, fallback.Continuation, fallback.Classification.Abstention); }
            var self = AfterArgument(invocation, parts, fallback.Continuation, depth);
            return Capture(operation, new(_factory.Conditional(self.Parts.HasValue, self.Parts.Value, fallback.Value), self.Block,
                FrontendSubsetClassification.Exact));
        });
    }

    private TotalBodyValue? NullableIsNull(IOperation operation, IOperation tested, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, tested, block, depth, (parts, current) =>
            new(Not(parts.HasValue), current, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue? NullableIsPattern(IOperation operation, IIsPatternOperation isPattern, IOperation input, ITypeSymbol underlying,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, input, block, depth, (parts, current) =>
            NullablePatternValue(operation, isPattern, input.Type!, underlying, parts, current, depth));
    }

    private static bool IsLiftedIncrement(IIncrementOrDecrementOperation increment)
    {
        return increment is { IsLifted: true, OperatorMethod: null } &&
            CSharpOperationSemantics.ModeledNullableUnderlying(increment.Target.Type) is { } stepped &&
            (CSharpOperationSemantics.IsLiftedArithmeticType(stepped) || CSharpOperationSemantics.IsWideEnum(stepped));
    }

    private (IrTerm HasValue, TotalScalarRule Rule) LiftedIncrementRule(IIncrementOrDecrementOperation increment, IrTerm current)
    {
        var parts = ReferenceParts(increment.Target.Type!, current);
        return (parts.HasValue, CSharpOperationSemantics.IntegerArithmetic(_factory,
            increment.Kind == OperationKind.Increment ? IrBinaryOperator.Add : IrBinaryOperator.Subtract,
            parts.Value, _factory.Integer(parts.Value.Type, 1L), increment.IsChecked));
    }

    private TotalBodyValue LiftedMemberIncrement(IIncrementOrDecrementOperation increment, IrTerm old, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        // Only a present value runs the arithmetic. The caller writes even
        // an empty result back to the field or through the setter.
        var (hasValue, rule) = LiftedIncrementRule(increment, old);
        return MaterializeNullable(increment, increment.Target.Type!, hasValue, present => ApplyRule(increment, rule, present), block);
    }

    private TotalBodyValue? LiftedIncrement(IOperation operation, IIncrementOrDecrementOperation increment, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return LiftedStore(operation, increment.Target, null, block, depth, current => LiftedIncrementRule(increment, current),
            returnsOld: increment.IsPostfix);
    }

    private TotalBodyValue? BoxedNullable(IOperation operation, IOperation operand, ITypeSymbol boxed, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return WithParts(operation, operand, block, depth, (parts, current) => BoxNullable(operation, parts, current, boxed));
    }

    // Reads a T? local or parameter, computes its new value and stores it:
    // step gives whether the new value has one and its rule, and a compound
    // assignment evaluates its right side after the read.
    private TotalBodyValue? LiftedStore(IOperation operation, IOperation target, ICompoundAssignmentOperation? compound, IrBlockId block, int depth,
        Func<IrTerm, (IrTerm HasValue, TotalScalarRule Rule)>? step, bool returnsOld)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var symbol = target switch
        {
            ILocalReferenceOperation local => (ISymbol)local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null
        };
        // A closure's copy of the variable would not see the store.
        if (symbol == null || RootClosure?.Captures.Contains(symbol, SymbolEqualityComparer.Default) == true ||
            !TryStorage(target, out var variable) || target.Type is not { } nullable)
        { return null; }
        var site = _context.Site(operation);
        var old = _context.Temporary(_factory.GetVariableInfo(variable).Type);
        _builder!.Assign(block, site, old, _factory.Variable(variable));
        IrTerm hasValue;
        TotalScalarRule rule;
        if (compound != null)
        {
            var lowered = BodyParts(compound.Value, block, depth + 1);
            if (lowered is not { Lowered.Classification.IsExact: true } right)
            {
                return Approximate(operation, lowered?.Lowered.Continuation ?? block,
                    lowered?.Lowered.Classification.Abstention ?? FrontendAbstention.UnsupportedOperationKind);
            }
            block = right.Lowered.Continuation;
            (hasValue, rule) = LiftedValue(compound.OperatorKind, compound.IsChecked, ReferenceParts(nullable, _factory.Variable(old)), right.Parts);
        }
        else
        { (hasValue, rule) = RepositoryParameterGuard.NotNull(step, nameof(step))(_factory.Variable(old)); }
        var updated = rule.Classification.IsExact
            ? MaterializeNullable(operation, nullable, hasValue, present => ApplyRule(operation, rule, present), block)
            : Approximate(operation, block, rule.Classification.Abstention);
        var mutation = _builder.Assign(updated.Continuation, site, variable, _context.BridgeValue(updated.Value, _factory.GetVariableInfo(variable).Type));
        _builder.Write(updated.Continuation, mutation.Operation, IrWriteRegion.Local);
        return new(returnsOld ? _factory.Variable(old) : updated.Value, updated.Continuation, updated.Classification);
    }

    // Boxing a T? yields null when it has no value, and otherwise a fresh box
    // of the value, as boxing the value itself does.
    private TotalBodyValue BoxNullable(IOperation operation, NullableParts parts, IrBlockId block, ITypeSymbol? boxed = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var type = _context.Type(operation.Type);
        if (parts.HasValue is IrBooleanTerm { Value: false })
        { return new(_factory.Null(type), block, FrontendSubsetClassification.Exact); }
        var site = _context.Site(operation);
        var result = _context.Temporary(type);
        var present = _builder!.CreateBlock("nullable:box");
        var absent = _builder.CreateBlock("nullable:box-null");
        var join = _builder.CreateBlock("nullable:box-join");
        _builder.Branch(block, site, parts.HasValue, present, absent);
        var box = boxed != null ? AllocateBox(operation, boxed, parts.Value, present) : AllocateValue(operation, present);
        _builder.Assign(box.Continuation, site, result, box.Value);
        _builder.Goto(box.Continuation, site, join);
        _builder.Assign(absent, site, result, _factory.Null(type));
        _builder.Goto(absent, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    // Equals(object) against null, a boxed T or a boxed T?; GetHashCode for
    // int, uint, bool and enums over them; ToString. The shape is decided
    // from the operation before anything is lowered.
    private Func<NullableParts, IrBlockId, TotalBodyValue>? NullableMember(IInvocationOperation member, ITypeSymbol underlying)
    {
        switch (member.TargetMethod.Name)
        {
            case "Equals" when member.Arguments.Length == 1 && member.TargetMethod.Parameters[0].Type.SpecialType == SpecialType.System_Object:
                {
                    var argument = member.Arguments[0].Value;
                    if (IsNullLiteral(argument))
                    { return (parts, current) => Capture(member, new(Not(parts.HasValue), current, FrontendSubsetClassification.Exact)); }
                    if (argument is not IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false }, Type.SpecialType: SpecialType.System_Object } boxing ||
                        boxing.Operand.Type is not { IsValueType: true } boxedType)
                    {
                        // Any other object: equal when it is a box of exactly T holding the value.
                        return !IsReferenceInput(argument.Type) || !IsBoxableValue(underlying) ? null : (parts, current) =>
                        {
                            var other = LowerBodyValue(argument, current, 1);
                            if (!other.Classification.IsExact)
                            { return Approximate(member, other.Continuation, other.Classification.Abstention); }
                            var self = AfterArgument(member, parts, other.Continuation, 1);
                            var isNull = _factory.Binary(IrBinaryOperator.Equal, other.Value, _factory.Null(other.Value.Type));
                            var boxOfT = RuntimeTest(other.Value, underlying, RuntimeTypeRelations.TestKind.Box);
                            var same = _factory.Conditional(boxOfT,
                                _factory.Binary(IrBinaryOperator.Equal, BoxRead(other.Value, underlying, _factory.Boolean(true)), self.Parts.Value),
                                _factory.Boolean(false));
                            return Capture(member, new(_factory.Conditional(isNull, Not(self.Parts.HasValue), And(self.Parts.HasValue, same)),
                                self.Block, FrontendSubsetClassification.Exact));
                        };
                    }
                    if (SymbolEqualityComparer.Default.Equals(boxedType, underlying))
                    {
                        return (parts, current) =>
                        {
                            var value = LowerBodyValue(boxing.Operand, current, 1);
                            if (!value.Classification.IsExact)
                            { return Approximate(member, value.Continuation, value.Classification.Abstention); }
                            var box = AllocateBox(boxing, boxedType, value.Value, value.Continuation);
                            var self = AfterArgument(member, parts, box.Continuation, 1);
                            return Capture(member, new(And(self.Parts.HasValue, _factory.Binary(IrBinaryOperator.Equal, self.Parts.Value, value.Value)),
                                self.Block, FrontendSubsetClassification.Exact));
                        };
                    }
                    if (!SymbolEqualityComparer.Default.Equals(boxedType, member.Instance!.Type))
                    { return null; }
                    return (parts, current) =>
                    {
                        var lowered = BodyParts(boxing.Operand, current, 1);
                        if (lowered is not { Lowered.Classification.IsExact: true } other)
                        {
                            return Approximate(member, lowered?.Lowered.Continuation ?? current,
                                lowered?.Lowered.Classification.Abstention ?? FrontendAbstention.UnsupportedOperationKind);
                        }
                        var box = BoxNullable(boxing, other.Parts, other.Lowered.Continuation, underlying);
                        var self = AfterArgument(member, parts, box.Continuation, 1);
                        return LiftedComparison(BinaryOperatorKind.Equals, self.Parts, other.Parts) is { } equal
                            ? Capture(member, new(equal, self.Block, FrontendSubsetClassification.Exact))
                            : Approximate(member, self.Block, FrontendAbstention.UnsupportedOperationKind);
                    };
                }
            case "GetHashCode" when member.Arguments.IsEmpty &&
                CSharpOperationSemantics.ScalarSpecialType(underlying) is SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Boolean:
                return (parts, current) =>
                {
                    var hash = underlying.SpecialType == SpecialType.System_Boolean
                        ? _factory.Conditional(parts.Value, _factory.Integer(1), _factory.Integer(0))
                        : CSharpOperationSemantics.ConvertInteger(_factory, parts.Value, _factory.IntegerType, false).Value;
                    return Capture(member, new(_factory.Conditional(parts.HasValue, hash, _factory.Integer(0)), current, FrontendSubsetClassification.Exact));
                };
            case "ToString" when member.Arguments.IsEmpty && FormattedToString(underlying, _context.Compilation) is { } format:
                return (parts, current) => NullableToString(member, underlying, format, parts, current);
            default:
                return null;
        }
    }

    // The receiver of a member that takes an argument, as the member reads it.
    // C# takes the receiver before the argument, and the member reads it when
    // it runs, so `before` is stale if the argument stored into it. A local or
    // parameter is then read again; another place that may have been stored
    // into is unknown.
    private (NullableParts Parts, IrBlockId Block) AfterArgument(IInvocationOperation member, NullableParts before, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var (variable, unchanged) = ReceiverAfterArguments?.Invoke(member) ?? default;
        if (unchanged)
        { return (before, block); }
        if (variable != null && BodyParts(variable, block, depth + 1) is { } read)
        {
            block = read.Lowered.Continuation;
            if (read.Lowered.Classification.IsExact)
            { return (read.Parts, block); }
        }
        var type = member.Instance!.Type!;
        var unknown = _context.Temporary(_context.Type(type));
        _builder!.Havoc(block, _context.Site(member), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
        return (ReferenceParts(type, _factory.Variable(unknown)), block);
    }

    // "" without a value; "True" or "False" for bool; otherwise the value's
    // ToString, which may use the current culture: an unknown call. Enums
    // inherit the parameterless method from System.Enum.
    private TotalBodyValue NullableToString(IInvocationOperation operation, ITypeSymbol underlying, IMethodSymbol format, NullableParts parts, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var empty = _factory.String(string.Empty);
        if (underlying.SpecialType == SpecialType.System_Boolean)
        {
            return Capture(operation, new(_factory.Conditional(parts.HasValue,
                _factory.Conditional(parts.Value, _factory.String("True"), _factory.String("False")), empty), block, FrontendSubsetClassification.Exact));
        }
        var site = _context.Site(operation);
        var result = _context.Temporary(empty.Type);
        var present = _builder!.CreateBlock("nullable:format");
        var absent = _builder.CreateBlock("nullable:format-empty");
        var join = _builder.CreateBlock("nullable:format-join");
        _builder.Branch(block, site, parts.HasValue, present, absent);
        if (ShadowCallSkeleton)
        { _builder.Havoc(present, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, result); }
        else
        {
            var formatted = EmitOpaqueCall(operation, format, [parts.Value], present, null, IrOpaqueCallEffects.All);
            present = formatted.Continuation;
            _builder.Assign(present, site, result, formatted.Value);
        }
        _builder.Goto(present, site, join);
        _builder.Assign(absent, site, result, empty);
        _builder.Goto(absent, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    // An operand that does not lower exactly leaves the whole operation
    // approximated, at the operation's own type.
    private TotalBodyValue? WithParts(IOperation operation, IOperation operand, IrBlockId block, int depth,
        Func<NullableParts, IrBlockId, TotalBodyValue> use)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        use = RepositoryParameterGuard.NotNull(use, nameof(use));
        return BodyParts(operand, block, depth + 1) is not { } lowered ? null
            : lowered.Lowered.Classification.IsExact ? use(lowered.Parts, lowered.Lowered.Continuation)
            : Approximate(operation, lowered.Lowered.Continuation, lowered.Lowered.Classification.Abstention);
    }

    private static bool IsComparison(BinaryOperatorKind kind)
    {
        return kind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or
            BinaryOperatorKind.GreaterThanOrEqual;
    }

    // `==` is true when neither or both have a value and the values are
    // equal; an ordering is false unless both have a value.
    private IrTerm? LiftedComparison(BinaryOperatorKind kind, NullableParts left, NullableParts right)
    {
        var rule = CSharpOperationSemantics.ApplyBinaryScalar(_factory,
            kind == BinaryOperatorKind.NotEquals ? BinaryOperatorKind.Equals : kind, false, left.Value, right.Value);
        var usable = rule.Classification.IsExact && rule.Throws.IsEmpty;
        var both = And(left.HasValue, right.HasValue);
        if (!usable || IsComparison(kind))
        { return usable ? And(both, rule.Value) : null; }
        var equal = Or(And(Not(left.HasValue), Not(right.HasValue)), And(both, rule.Value));
        return kind == BinaryOperatorKind.Equals ? equal : Not(equal);
    }

    private static bool IsNumericOrEnum(ITypeSymbol type)
    {
        return CSharpOperationSemantics.IsFloatingPoint(type) ||
            CSharpOperationSemantics.IsLiftedArithmeticType(type) ||
            CSharpOperationSemantics.IsEnum(type);
    }

    // Lifted built-in conversions involving floating-point/decimal types, and
    // unwrapping an opaque Nullable<S> to S (or numeric/enum target).
    private TotalBodyValue? OpaqueNullableConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var sourceNullable = CompilerIdentityBridge.GetNullableUnderlyingType(conversion.Operand.Type);
        var targetNullable = CompilerIdentityBridge.GetNullableUnderlyingType(conversion.Type);
        var sourceBase = sourceNullable ?? conversion.Operand.Type!;
        var targetBase = targetNullable ?? conversion.Type!;
        var sameBase = SymbolEqualityComparer.Default.Equals(sourceBase, targetBase);
        var getter = targetNullable == null
            ? conversion.Operand.Type!.GetMembers("Value").OfType<IPropertySymbol>().FirstOrDefault()?.GetMethod
            : null;
        var checkedContext = sameBase ? false : ConversionChecked(conversion);
        if (!sameBase && (!IsNumericOrEnum(sourceBase) || !IsNumericOrEnum(targetBase) || checkedContext == null) ||
            targetNullable == null && getter == null)
        { return null; }
        var isChecked = checkedContext!.Value;
        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        var current = operand.Continuation;
        if (getter != null)
        {
            // Unwrapping an opaque Nullable<S> faults via Nullable<S>.get_Value when empty.
            var site = _context.Site(conversion);
            var absent = _builder!.CreateBlock("nullable:no-value");
            var held = _builder.CreateBlock("nullable:value");
            _builder.Branch(current, site, Unknown(conversion, current), held, absent);
            var fault = EmitOpaqueCall(conversion, getter, [], absent, null, IrOpaqueCallEffects.All).Continuation;
            _builder.Throw(fault, site, IrExceptionKind.Unknown, ExceptionTarget?.Invoke(IrExceptionKind.Unknown, site) ?? _exceptionalExit);
            current = held;
        }
        if (!sameBase && CSharpOperationSemantics.ConversionMayOverflow(sourceBase, targetBase, isChecked))
        {
            current = ApplyRule(conversion, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.Overflow, Unknown(conversion, current))],
                FrontendSubsetClassification.Exact), current).Continuation;
        }
        return Capture(conversion, new(Unknown(conversion, current, _context.Type(conversion.Type)), current, FrontendSubsetClassification.Exact));
    }

    // A conversion from T? to a reference returns null for an empty input.
    // Only the present branch calls the conversion from T.
    private TotalBodyValue? LiftedReferenceConversion(IConversionOperation operation, IMethodSymbol method, ITypeSymbol source,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (IsSharpProofApi(method.ContainingNamespace) || !CSharpOperationSemantics.IsReferenceDomain(operation.Type) ||
            !method.DeclaringSyntaxReferences.IsEmpty &&
                (TypeInitializationFree?.Invoke(method.ContainingType) != true || HasNoPreconditions?.Invoke(method, _context) != true))
        { return null; }
        var operand = LowerBodyValue(operation.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
        var parts = CSharpOperationSemantics.ModeledNullableUnderlying(operation.Operand.Type) != null
            ? ReferenceParts(operation.Operand.Type!, operand.Value)
            : UnknownNullableParts(operation, source, operand.Continuation);
        var site = _context.Site(operation);
        var result = _context.Temporary(_context.Type(operation.Type));
        var present = _builder!.CreateBlock("nullable:conversion");
        var absent = _builder.CreateBlock("nullable:conversion-null");
        var join = _builder.CreateBlock("nullable:conversion-join");
        _builder.Branch(operand.Continuation, site, parts.HasValue, present, absent);
        var called = EmitOpaqueCall(operation, method, [parts.Value], present, null, IrOpaqueCallEffects.All);
        _builder.Assign(called.Continuation, site, result, called.Value);
        _builder.Goto(called.Continuation, site, join);
        _builder.Assign(absent, site, result, _factory.Null(called.Value.Type));
        _builder.Goto(absent, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    // A lifted user-defined operator declared in another assembly: evaluate
    // operands left to right, then branch on whether both (or the) operand has
    // a value to invoke the underlying metadata operator with its effects.
    private TotalBodyValue? EmitLiftedMetadataOperator(IOperation operation, IMethodSymbol method,
        ImmutableArray<IOperation> operands, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Length != operands.Length ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None || !CSharpOperationSemantics.IsValueDomain(parameter.Type)) ||
            !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !CSharpOperationSemantics.IsValueDomain(operation.Type) ||
            MetadataCallee?.Invoke(method) != null)
        { return null; }
        foreach (var operand in operands)
        {
            var lowered = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(operand), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
        }
        var site = _context.Site(operation);
        var present = _builder!.CreateBlock("nullable:lifted-call");
        var absent = _builder.CreateBlock("nullable:lifted-null");
        var join = _builder.CreateBlock("nullable:lifted-join");
        _builder.Branch(block, site, Unknown(operation, block), present, absent);
        var arguments = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        foreach (var parameter in method.Parameters)
        { arguments.Add(Unknown(operation, present, _context.Type(parameter.Type))); }
        var called = EmitOpaqueCall(operation, method, arguments.MoveToImmutable(), present, null,
            OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All);
        _builder.Goto(called.Continuation, site, join);
        _builder.Goto(absent, site, join);
        return Capture(operation, new(Unknown(operation, join, _context.Type(operation.Type)), join, FrontendSubsetClassification.Exact));
    }

    // C# spec §12.14.8: comparing any Nullable<T> with the null literal tests
    // HasValue directly and never invokes a user-defined operator == / !=.
    private TotalBodyValue? LiftedNullCheck(IBinaryOperation binary, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var tested = IsNullLiteral(binary.LeftOperand) ? binary.RightOperand : binary.LeftOperand;
        if (CSharpOperationSemantics.ModeledNullableUnderlying(tested.Type) != null)
        {
            return WithParts(binary, tested, block, depth, (parts, current) =>
                Capture(binary, new(binary.OperatorKind == BinaryOperatorKind.Equals ? Not(parts.HasValue) : parts.HasValue,
                    current, FrontendSubsetClassification.Exact)));
        }
        return AllowOpaqueCalls && CompilerIdentityBridge.GetNullableUnderlyingType(tested.Type) != null
            ? UnknownNullableResult(binary, tested, block, depth)
            : null;
    }

    private TotalBodyValue? LiftedBinary(IBinaryOperation binary, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (AllowOpaqueCalls &&
            CompilerIdentityBridge.GetNullableUnderlyingType(binary.LeftOperand.Type) is { } leftFloat &&
            CompilerIdentityBridge.GetNullableUnderlyingType(binary.RightOperand.Type) is { } rightFloat &&
            CSharpOperationSemantics.IsFloatingPoint(leftFloat) && leftFloat.SpecialType == rightFloat.SpecialType &&
            binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply or
                BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder or BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or
                BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or
                BinaryOperatorKind.GreaterThanOrEqual)
        {
            var leftOp = LowerBodyValue(binary.LeftOperand, block, depth + 1);
            if (!leftOp.Classification.IsExact)
            { return Approximate(binary, leftOp.Continuation, leftOp.Classification.Abstention); }
            var rightOp = LowerBodyValue(binary.RightOperand, leftOp.Continuation, depth + 1);
            if (!rightOp.Classification.IsExact)
            { return Approximate(binary, rightOp.Continuation, rightOp.Classification.Abstention); }
            var after = rightOp.Continuation;
            if (leftFloat.SpecialType == SpecialType.System_Decimal)
            {
                return ApplyRule(binary, DecimalRule(binary, _context.Type(binary.Type),
                    CSharpOperationSemantics.DecimalFaults(binary.OperatorKind, binary.RightOperand), after), after);
            }
            return Capture(binary, new(Unknown(binary, after, _context.Type(binary.Type)), after, FrontendSubsetClassification.Exact));
        }
        if (CSharpOperationSemantics.ModeledNullableUnderlying(binary.LeftOperand.Type) is not { } leftType ||
            CSharpOperationSemantics.ModeledNullableUnderlying(binary.RightOperand.Type) is not { } rightType ||
            !CSharpOperationSemantics.IsScalar(leftType) || !CSharpOperationSemantics.IsScalar(rightType))
        { return null; }
        var comparison = binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals || IsComparison(binary.OperatorKind);
        if (comparison ? binary.Type?.SpecialType != SpecialType.System_Boolean ||
                IsComparison(binary.OperatorKind) && leftType.SpecialType == SpecialType.System_Boolean
            : LiftedShape(binary.OperatorKind, leftType, rightType, CSharpOperationSemantics.ModeledNullableUnderlying(binary.Type)) == LiftedKind.None)
        { return null; }
        var leftLowered = BodyParts(binary.LeftOperand, block, depth + 1);
        if (leftLowered is not { Lowered.Classification.IsExact: true } left)
        {
            return leftLowered is { } failedLeft ? Approximate(binary, failedLeft.Lowered.Continuation,
                failedLeft.Lowered.Classification.Abstention) : null;
        }
        var rightLowered = BodyParts(binary.RightOperand, left.Lowered.Continuation, depth + 1);
        if (rightLowered is not { Lowered.Classification.IsExact: true } right)
        {
            return rightLowered is { } failedRight ? Approximate(binary, failedRight.Lowered.Continuation,
                failedRight.Lowered.Classification.Abstention) : null;
        }
        var current = right.Lowered.Continuation;
        if (comparison)
        {
            return LiftedComparison(binary.OperatorKind, left.Parts, right.Parts) is { } compared
                ? Capture(binary, new(compared, current, FrontendSubsetClassification.Exact))
                : Approximate(binary, current, FrontendAbstention.UnsupportedOperationKind);
        }
        var (hasValue, rule) = LiftedValue(binary.OperatorKind, binary.IsChecked, left.Parts, right.Parts);
        // An integer operator runs, and may fault, only when both have a value.
        return rule.Classification.IsExact
            ? MaterializeNullable(binary, binary.Type!, hasValue, present => ApplyRule(binary, rule, present), current)
            : Approximate(binary, current, rule.Classification.Abstention);
    }

    private enum LiftedKind
    {
        None = 0,
        Integer = 1,
        Boolean = 2
    }

    // Lifted integer arithmetic on equal operand types (any shift count),
    // wide enum addition and subtraction, and the bool? operators & | ^.
    private static LiftedKind LiftedShape(BinaryOperatorKind kind, ITypeSymbol left, ITypeSymbol right, ITypeSymbol? result)
    {
        if (left.SpecialType == SpecialType.System_Boolean && right.SpecialType == SpecialType.System_Boolean &&
            result?.SpecialType == SpecialType.System_Boolean)
        { return kind is BinaryOperatorKind.And or BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr ? LiftedKind.Boolean : LiftedKind.None; }
        if (CSharpOperationSemantics.IsWideEnumArithmetic(kind, left, right))
        { return result != null && CSharpOperationSemantics.IsScalar(result) ? LiftedKind.Integer : LiftedKind.None; }
        // Bitwise operators on two values of one enum type act on the underlying integers.
        if (CSharpOperationSemantics.IsEnum(left) && SymbolEqualityComparer.Default.Equals(left, right) &&
            SymbolEqualityComparer.Default.Equals(left, result))
        { return kind is BinaryOperatorKind.And or BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr ? LiftedKind.Integer : LiftedKind.None; }
        return CSharpOperationSemantics.IsLiftedArithmeticType(result) && CSharpOperationSemantics.IsLiftedArithmeticType(left) &&
            CSharpOperationSemantics.IsLiftedArithmeticType(right) &&
            (CSharpOperationSemantics.IsShift(kind) || SymbolEqualityComparer.Default.Equals(left, right))
            ? LiftedKind.Integer : LiftedKind.None;
    }

    // Whether the result has a value, and the rule for that value. bool? & and
    // | are three-valued: false & null is false and true | null is true.
    private (IrTerm HasValue, TotalScalarRule Rule) LiftedValue(BinaryOperatorKind kind, bool isChecked, NullableParts left, NullableParts right)
    {
        var both = And(left.HasValue, right.HasValue);
        if (left.Value.Type == _factory.BooleanType && kind is BinaryOperatorKind.And or BinaryOperatorKind.Or)
        {
            var leftDecides = And(left.HasValue, kind == BinaryOperatorKind.And ? Not(left.Value) : left.Value);
            var rightDecides = And(right.HasValue, kind == BinaryOperatorKind.And ? Not(right.Value) : right.Value);
            var value = kind == BinaryOperatorKind.And ? And(both, And(left.Value, right.Value)) : Or(leftDecides, rightDecides);
            return (Or(both, Or(leftDecides, rightDecides)), new(value, [], FrontendSubsetClassification.Exact));
        }
        return (both, CSharpOperationSemantics.ApplyBinaryScalar(_factory, kind, isChecked, left.Value, right.Value));
    }

    private TotalBodyValue? LiftedUnary(IUnaryOperation unary, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (AllowOpaqueCalls && unary.OperatorKind is UnaryOperatorKind.Plus or UnaryOperatorKind.Minus &&
            CompilerIdentityBridge.GetNullableUnderlyingType(unary.Operand.Type) is { } floatOperand &&
            CSharpOperationSemantics.IsFloatingPoint(floatOperand) &&
            CompilerIdentityBridge.GetNullableUnderlyingType(unary.Type)?.SpecialType == floatOperand.SpecialType)
        { return UnknownNullableResult(unary, unary.Operand, block, depth); }
        if (CSharpOperationSemantics.ModeledNullableUnderlying(unary.Operand.Type) is not { } operandType ||
            CSharpOperationSemantics.ModeledNullableUnderlying(unary.Type) is not { } resultType ||
            !(unary.OperatorKind == UnaryOperatorKind.Not && operandType.SpecialType == SpecialType.System_Boolean ||
                unary.OperatorKind is UnaryOperatorKind.Minus or UnaryOperatorKind.Plus or UnaryOperatorKind.BitwiseNegation &&
                CSharpOperationSemantics.IsLiftedArithmeticType(operandType) && CSharpOperationSemantics.IsLiftedArithmeticType(resultType)))
        { return null; }
        var lowered = BodyParts(unary.Operand, block, depth + 1);
        if (lowered is not { Lowered.Classification.IsExact: true } operand)
        { return lowered is { } failed ? Approximate(unary, failed.Lowered.Continuation, failed.Lowered.Classification.Abstention) : null; }
        var rule = CSharpOperationSemantics.ApplyUnaryScalar(_factory, unary.OperatorKind, unary.IsChecked, operand.Parts.Value,
            _context.Type(resultType));
        return rule.Classification.IsExact
            ? MaterializeNullable(unary, unary.Type!, operand.Parts.HasValue, present => ApplyRule(unary, rule, present),
                operand.Lowered.Continuation)
            : Approximate(unary, operand.Lowered.Continuation, rule.Classification.Abstention);
    }

    // A pattern over a T? input: null, a constant or relational test of the
    // value, the type T itself (with or without a declaration), not, and/or.
    private IrTerm? NullablePattern(IPatternOperation pattern, ITypeSymbol nullable, ITypeSymbol underlying, NullableParts parts, int depth,
        bool top = false)
    {
        Spend?.Invoke();
        if (depth >= 256)
        { return null; }
        if (SymbolEqualityComparer.Default.Equals(pattern.InputType, underlying))
        {
            // The right side of `and` sees the value the left side narrowed to.
            return CSharpOperationSemantics.IsScalar(underlying) && BuiltInPattern(pattern, underlying, parts.Value, depth + 1) is { } narrowed
                ? And(parts.HasValue, narrowed) : null;
        }
        // Any other input type falls to the refusal below.
        switch (SymbolEqualityComparer.Default.Equals(pattern.InputType, nullable) ? pattern : null)
        {
            case IDiscardPatternOperation:
                return _factory.Boolean(true);
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                return Not(parts.HasValue);
            case IConstantPatternOperation constant when CSharpOperationSemantics.IsScalar(underlying):
                {
                    var value = constant.Value is IConversionOperation { Conversion.IsNullable: true } converted ? converted.Operand : constant.Value;
                    return CSharpOperationSemantics.ScalarPatternConstant(_factory, value, underlying, parts.Value.Type) is { } literal
                        ? And(parts.HasValue, _factory.Binary(IrBinaryOperator.Equal, parts.Value, literal)) : null;
                }
            case IRelationalPatternOperation relational when CSharpOperationSemantics.IsLiftedArithmeticType(underlying) &&
                IsComparison(relational.OperatorKind) && CSharpOperationSemantics.TryBinary(relational.OperatorKind, out var kind):
                {
                    var value = relational.Value is IConversionOperation { Conversion.IsNullable: true } converted ? converted.Operand : relational.Value;
                    return CSharpOperationSemantics.ScalarPatternConstant(_factory, value, underlying, parts.Value.Type) is { } bound
                        ? And(parts.HasValue, _factory.Binary(kind, parts.Value, bound)) : null;
                }
            case ITypePatternOperation typePattern when SymbolEqualityComparer.Default.Equals(typePattern.MatchedType, underlying):
                return parts.HasValue;
            case IDeclarationPatternOperation declaration when top || declaration.DeclaredSymbol == null:
                return SymbolEqualityComparer.Default.Equals(declaration.MatchedType, underlying) ? parts.HasValue : null;
            // `{ }`: the value is present.
            case IRecursivePatternOperation { DeconstructSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } present
                when top || present.DeclaredSymbol == null:
                return SymbolEqualityComparer.Default.Equals(present.NarrowedType, underlying) ? parts.HasValue : null;
            case INegatedPatternOperation negated:
                return NullablePattern(negated.Pattern, nullable, underlying, parts, depth + 1) is { } inner ? Not(inner) : null;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } combined:
                {
                    if (NullablePattern(combined.LeftPattern, nullable, underlying, parts, depth + 1) is not { } left ||
                        NullablePattern(combined.RightPattern, nullable, underlying, parts, depth + 1) is not { } right)
                    { return null; }
                    return combined.OperatorKind == BinaryOperatorKind.And ? And(left, right) : Or(left, right);
                }
            default:
                return null;
        }
    }

    // ---- Clauses ----

    private (NullableParts Parts, GuardedExpression Lowered)? ClauseParts(IOperation operation, TotalParameterState state, int depth)
    {
        var underlying = CSharpOperationSemantics.ModeledNullableUnderlying(operation.Type);
        var identity = IdentityOperand(operation);
        if (underlying == null || identity != null)
        { return underlying == null ? null : ClauseParts(identity!, state, depth + 1); }
        var none = new NullableParts(_factory.Boolean(false), CSharpOperationSemantics.DefaultValue(_factory, _context.Type(underlying)));
        if (IsNullLiteral(operation))
        { return (none, Exact(_factory.Boolean(true))); }
        if (operation is IConversionOperation conversion && IsNullableConversion(conversion, out var target, AllowOpaqueCalls))
        {
            if (CSharpOperationSemantics.ModeledNullableUnderlying(conversion.Operand.Type) is { } liftedSource)
            {
                if (ClauseParts(conversion.Operand, state, depth + 1) is not { } inner ||
                    !inner.Lowered.Classification.IsExact ||
                    CarriedValue(conversion, liftedSource, target, inner.Parts.Value, inner.Parts.HasValue) is not { } widened)
                { return null; }
                return (new(inner.Parts.HasValue, widened.Value), WithFaults(inner.Lowered, widened));
            }
            var operand = LowerClause(conversion.Operand, state, depth + 1);
            if (!operand.Classification.IsExact)
            { return (none, operand); }
            return CarriedValue(conversion, conversion.Operand.Type!, target, operand.Value, _factory.Boolean(true)) is { } carried
                ? (new(_factory.Boolean(true), carried.Value), WithFaults(operand, carried)) : null;
        }
        // Lifted arithmetic: it faults only when both operands have a value.
        if (operation is IBinaryOperation { IsLifted: true, OperatorMethod: null } binary &&
            CSharpOperationSemantics.ModeledNullableUnderlying(binary.LeftOperand.Type) is { } leftType &&
            CSharpOperationSemantics.ModeledNullableUnderlying(binary.RightOperand.Type) is { } rightType &&
            LiftedShape(binary.OperatorKind, leftType, rightType, underlying) != LiftedKind.None)
        {
            if (ClauseParts(binary.LeftOperand, state, depth + 1) is not { } left || ClauseParts(binary.RightOperand, state, depth + 1) is not { } right)
            { return null; }
            // Parts are well typed even when an operand did not lower, so the rule can be built first.
            var (both, rule) = LiftedValue(binary.OperatorKind, binary.IsChecked, left.Parts, right.Parts);
            var classification = First([left.Lowered.Classification, right.Lowered.Classification, rule.Classification]);
            if (!classification.IsExact)
            { return (none, Failed(operation, classification.Abstention)); }
            IrTerm safe = And(left.Lowered.SafeCondition, right.Lowered.SafeCondition);
            foreach (var fault in rule.Throws)
            { safe = And(safe, Or(Not(both), Not(fault.Condition))); }
            return (new(both, _factory.Conditional(both, rule.Value, none.Value)), new(_factory.Boolean(true), safe, FrontendSubsetClassification.Exact));
        }
        var reference = LowerClause(operation, state, depth + 1);
        return (reference.Classification.IsExact ? ReferenceParts(operation.Type!, reference.Value) : none, reference);
    }

    private GuardedExpression WithFaults(GuardedExpression lowered, TotalScalarRule rule)
    {
        lowered = RepositoryParameterGuard.NotNull(lowered, nameof(lowered));
        var safe = lowered.SafeCondition;
        foreach (var fault in rule.Throws)
        { safe = And(safe, Not(fault.Condition)); }
        return new(lowered.Value, safe, lowered.Classification);
    }

    private GuardedExpression? NullableClause(IOperation operation, TotalParameterState state, int depth)
    {
        switch (operation)
        {
            case IPropertyReferenceOperation { Instance: { } instance, Property.Name: "HasValue" or "Value" } property when
                CSharpOperationSemantics.ModeledNullableUnderlying(instance.Type) is { }:
                return WithClauseParts(operation, instance, state, depth, (parts, lowered) => property.Property.Name == "HasValue"
                    ? new(parts.HasValue, lowered.SafeCondition, FrontendSubsetClassification.Exact)
                    : new(parts.Value, And(lowered.SafeCondition, parts.HasValue), FrontendSubsetClassification.Exact));
            case IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsNullable: true, IsUserDefined: false }
            } unwrap when CSharpOperationSemantics.ModeledNullableUnderlying(unwrap.Operand.Type) is { } underlying &&
                unwrap.Type is { } unwrapped && CSharpOperationSemantics.ModeledNullableUnderlying(unwrapped) == null &&
                CanCarry(underlying, unwrapped) &&
                (SymbolEqualityComparer.Default.Equals(underlying, unwrapped) || ConversionChecked(unwrap) != null):
                return WithClauseParts(operation, unwrap.Operand, state, depth, (parts, lowered) =>
                {
                    var present = new GuardedExpression(parts.Value, And(lowered.SafeCondition, parts.HasValue), FrontendSubsetClassification.Exact);
                    if (SymbolEqualityComparer.Default.Equals(underlying, unwrapped))
                    { return present; }
                    var rule = CSharpOperationSemantics.ConvertInteger(_factory, parts.Value, _context.Type(unwrapped), ConversionChecked(unwrap)!.Value);
                    return rule.Classification.IsExact ? WithFaults(new(rule.Value, present.SafeCondition, FrontendSubsetClassification.Exact), rule)
                        : Failed(operation, rule.Classification.Abstention);
                });
            case IInvocationOperation { Instance: { } instance, TargetMethod.Name: "GetValueOrDefault" } invocation when
                CSharpOperationSemantics.ModeledNullableUnderlying(instance.Type) is { } && invocation.Arguments.Length <= 1:
                return WithClauseParts(operation, instance, state, depth, (parts, lowered) =>
                {
                    if (invocation.Arguments.IsEmpty)
                    { return new(parts.Value, lowered.SafeCondition, FrontendSubsetClassification.Exact); }
                    var fallback = LowerClause(invocation.Arguments[0].Value, state, depth + 1);
                    return fallback.Classification.IsExact
                        ? new(_factory.Conditional(parts.HasValue, parts.Value, fallback.Value), And(lowered.SafeCondition, fallback.SafeCondition),
                            FrontendSubsetClassification.Exact)
                        : Failed(operation, fallback.Classification.Abstention);
                });
            case IBinaryOperation { IsLifted: true, OperatorMethod: null } binary when
                binary.Type?.SpecialType == SpecialType.System_Boolean &&
                (binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals || IsComparison(binary.OperatorKind)) &&
                CSharpOperationSemantics.ModeledNullableUnderlying(binary.LeftOperand.Type) is { } leftType &&
                CSharpOperationSemantics.ModeledNullableUnderlying(binary.RightOperand.Type) is { } rightType &&
                CSharpOperationSemantics.IsScalar(leftType) && CSharpOperationSemantics.IsScalar(rightType) &&
                !(IsComparison(binary.OperatorKind) && leftType.SpecialType == SpecialType.System_Boolean):
                {
                    if (ClauseParts(binary.LeftOperand, state, depth + 1) is not { } left || ClauseParts(binary.RightOperand, state, depth + 1) is not { } right)
                    { return null; }
                    var classification = First([left.Lowered.Classification, right.Lowered.Classification]);
                    if (!classification.IsExact)
                    { return Failed(operation, classification.Abstention); }
                    return LiftedComparison(binary.OperatorKind, left.Parts, right.Parts) is { } compared
                        ? new(compared, And(left.Lowered.SafeCondition, right.Lowered.SafeCondition), FrontendSubsetClassification.Exact)
                        : Failed(operation, FrontendAbstention.UnsupportedOperationKind);
                }
            default:
                return null;
        }
    }

    private GuardedExpression? WithClauseParts(IOperation operation, IOperation operand, TotalParameterState state, int depth,
        Func<NullableParts, GuardedExpression, GuardedExpression> use)
    {
        use = RepositoryParameterGuard.NotNull(use, nameof(use));
        if (ClauseParts(operand, state, depth + 1) is not { } lowered)
        { return null; }
        return lowered.Lowered.Classification.IsExact ? use(lowered.Parts, lowered.Lowered)
            : Failed(operation, lowered.Lowered.Classification.Abstention);
    }
}
