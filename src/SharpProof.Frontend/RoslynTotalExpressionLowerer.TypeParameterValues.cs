using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// Operations on the value of a type parameter, which may be a reference, a value or a
// nullable value: a built-in conversion to or from it, `x as T` and a null test. Such a
// conversion may box or unbox. No user-defined conversion applies to it.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? TypeParameterConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || conversion.OperatorMethod != null || !conversion.IsTryCast && !conversion.Conversion.Exists || conversion.Conversion.IsUserDefined ||
            conversion.Type is not { } target || conversion.Operand.Type is not { } source ||
            !IsConvertibleSide(source))
        { return null; }
        var nullable = CompilerIdentityBridge.GetNullableUnderlyingType(target);
        if (!IsParameterConversion(conversion, source, target, nullable) ||
            // A frame that knows what a type parameter stands for keeps the paths that use it.
            IsSpecialized(target) || IsSpecialized(source))
        { return null; }
        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        var type = _context.Type(target);
        var value = operand.Value;
        var current = operand.Continuation;
        if (conversion.Conversion.IsIdentity)
        { return new(value.Type == type ? value : Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact); }
        // Only a static type says that a null term is a null reference: a
        // struct behind a type parameter may be modeled as null.
        var sourceIsReference = source.IsReferenceType;
        // Between reference types the conversion keeps the object (unless the
        // target is a one-dimensional array sequence sort). Otherwise nothing
        // is known of the result: neither its identity nor its contents.
        var keeps = sourceIsReference && target.IsReferenceType &&
            (value.Type == type || _factory.GetTypeInfo(type).Kind != IrTypeKind.Sequence && _factory.CanCast(type, value));
        if (AsksObject(conversion.Operand, source, target))
        { current = AskObject(conversion, value, current); }
        // A value that may not be a reference is boxed first, which may
        // allocate. A reference type's box is the reference itself.
        if (!sourceIsReference)
        { AllocationMayHappen(conversion, current, "boxing"); }
        if (conversion.IsTryCast)
        {
            // `x as T`: the same object or null. Which one is unknown.
            return keeps
                ? Capture(conversion, new(_factory.Conditional(Unknown(conversion, current), _context.BridgeValue(value, type),
                    _factory.Null(type)), current, FrontendSubsetClassification.Exact))
                : new(Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact);
        }
        var isNull = sourceIsReference ? _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)) : null;
        if (!conversion.Conversion.IsImplicit)
        {
            var faults = ImmutableArray.CreateBuilder<TotalThrow>();
            if (!target.IsReferenceType && nullable == null)
            {
                // Unboxing null throws for a value type, and gives the default
                // for a reference type or a nullable value.
                var unboxesNull = isNull == null ? Unknown(conversion, current) :
                    target.IsValueType ? isNull : And(isNull, Unknown(conversion, current));
                faults.Add(new(IrExceptionKind.NullReference, unboxesNull));
            }
            var fails = Unknown(conversion, current);
            faults.Add(new(IrExceptionKind.InvalidCast, isNull == null ? fails : And(Not(isNull), fails)));
            current = ApplyRule(conversion, new TotalScalarRule(_factory.Boolean(true), faults.ToImmutable(),
                FrontendSubsetClassification.Exact), current).Continuation;
        }
        return keeps
            ? Capture(conversion, new(_context.BridgeValue(value, type), current, FrontendSubsetClassification.Exact))
            : new(Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact);
    }

    private static bool IsParameterConversion(IConversionOperation conversion, ITypeSymbol source, ITypeSymbol target, ITypeSymbol? underlying)
    {
        if (underlying == null)
        { return (source is ITypeParameterSymbol || target is ITypeParameterSymbol) && IsConvertibleSide(target); }
        // `value as V?` can box an open type parameter, even when V is a scalar.
        // A reference can also be unboxed explicitly to an open `T?`.
        return conversion.IsTryCast && source is ITypeParameterSymbol ||
            source.IsReferenceType && underlying is ITypeParameterSymbol { AllowsRefLikeType: false };
    }

    private bool IsSpecialized(ITypeSymbol type)
    {
        return !SymbolEqualityComparer.Default.Equals(_context.SpecializeSourceType(type), type);
    }

    private static bool IsConvertibleSide(ITypeSymbol type)
    {
        return type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
            type is { TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Delegate } ||
            type is IArrayTypeSymbol && CSharpOperationSemantics.IsReferenceDomain(type);
    }

    // `new T()` invokes Activator.CreateInstance<T>(), running T's public
    // parameterless constructor (which may allocate, write, read, lock or throw).
    private TotalBodyValue? TypeParameterCreation(ITypeParameterObjectCreationOperation creation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || creation.Initializer != null ||
            creation.Type is not ITypeParameterSymbol { AllowsRefLikeType: false } parameter ||
            IsSpecialized(parameter))
        { return null; }
        const string boundary = "type-parameter-new";
        var site = _context.OpaqueCallSite(creation, IrOpaqueCallEffects.All, boundary);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, site, null, member, null);
        var throws = Unknown(creation, block);
        var created = Fresh(creation, _context.Type(parameter), block);
        return ApplyRule(creation, new TotalScalarRule(created, [new(IrExceptionKind.Unknown, throws)],
            FrontendSubsetClassification.Exact), block);
    }

    private IrVariableTerm Fresh(IOperation operation, IrTypeId type, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = _context.Temporary(type);
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        return _factory.Variable(target);
    }

    private IrVariableTerm Unknown(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return Fresh(operation, _factory.BooleanType, block);
    }

    // A possible allocation, with no write and no call of user code.
    private void AllocationMayHappen(IOperation operation, IrBlockId block, string boundary)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, boundary);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, site, null, member, null);
    }

    // A value type is never null, which the model also allows. The compiler tests a value-type T through `box`, which only
    // an optimizing JIT folds.
    private TotalBodyValue TypeParameterNullTest(IOperation operation, IOperation nullTested, ITypeParameterSymbol typeParameter,
        bool nullWhenTrue, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var tested = LowerBodyValue(nullTested, block, depth + 1);
        if (!tested.Classification.IsExact)
        { return Approximate(operation, tested.Continuation, tested.Classification.Abstention); }
        if (!typeParameter.IsReferenceType &&
            _context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation { Options.OptimizationLevel: OptimizationLevel.Release })
        { AllocationMayHappen(operation, tested.Continuation, "null-test-boxing"); }
        // A frame that specializes T to a scalar or a struct holds a value,
        // never null, even where a modeled struct's default is null. A
        // nullable value type without a value tests as null.
        var isNull = _factory.GetTypeInfo(tested.Value.Type).Kind is IrTypeKind.Reference or IrTypeKind.String or IrTypeKind.Sequence &&
                _context.SpecializeSourceType(typeParameter) is not
                {
                    IsValueType: true, OriginalDefinition.SpecialType: not SpecialType.System_Nullable_T
                }
            ? _factory.Binary(IrBinaryOperator.Equal, tested.Value, _factory.Null(tested.Value.Type))
            : _factory.Boolean(false);
        return Capture(operation, new(nullWhenTrue ? isNull : Not(isNull), tested.Continuation, FrontendSubsetClassification.Exact));
    }
}
