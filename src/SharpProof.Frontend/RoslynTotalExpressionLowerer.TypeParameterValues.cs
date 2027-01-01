using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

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
        var sourceIsReference = source.IsReferenceType;
        var keeps = sourceIsReference && target.IsReferenceType &&
            (value.Type == type || _factory.GetTypeInfo(type).Kind != IrTypeKind.Sequence && _factory.CanCast(type, value));
        if (AsksObject(conversion.Operand, source, target))
        { current = AskObject(conversion, value, current); }
        if (!sourceIsReference)
        { AllocationMayHappen(conversion, current, "boxing"); }
        if (conversion.IsTryCast)
        {
            return keeps
                ? Capture(conversion, new(_factory.Conditional(Unknown(conversion, current), _context.BridgeValue(value, type),
                    _factory.Null(type)), current, FrontendSubsetClassification.Exact))
                : new(Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact);
        }
        var isNull = sourceIsReference ? _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)) : null;
        if (!conversion.Conversion.IsImplicit)
        {
            var faults = ImmutableArray.CreateBuilder<TotalThrow>();
            var sourceCanBeNull = !source.IsValueType || CompilerIdentityBridge.GetNullableUnderlyingType(source) != null;
            if (!target.IsReferenceType && nullable == null && sourceCanBeNull)
            {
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
        return source is ITypeParameterSymbol && !underlying.IsRefLikeType && CSharpOperationSemantics.IsValueDomain(underlying) ||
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
            type is IArrayTypeSymbol && CSharpOperationSemantics.IsReferenceDomain(type) ||
            type is { IsValueType: true, IsRefLikeType: false } && CSharpOperationSemantics.IsValueDomain(type);
    }

    private TotalBodyValue? DefaultConstruction(IOperation creation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var constructor = creation is IObjectCreationOperation direct ? direct.Constructor :
            (_context.KnownValueType(creation.Type) as INamedTypeSymbol)?.InstanceConstructors.FirstOrDefault(static candidate => candidate.Parameters.IsEmpty);
        if (constructor is { IsImplicitlyDeclared: true, Parameters.IsEmpty: true, ContainingType: { IsValueType: true } value } &&
            (creation is IObjectCreationOperation || value is { IsRefLikeType: false, StaticConstructors.IsEmpty: true }))
        {
            var type = _context.Type(value);
            if (CSharpOperationSemantics.IsScalar(value) || CSharpOperationSemantics.IsModeledStruct(value) ||
                CSharpOperationSemantics.ModeledNullableUnderlying(value) != null)
            { return new(CSharpOperationSemantics.DefaultValue(_factory, type), block, FrontendSubsetClassification.Exact); }
            if (AllowOpaqueCalls && value.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            { return new(Fresh(creation, type, block), block, FrontendSubsetClassification.Exact); }
        }
        return AllowOpaqueCalls && creation is ITypeParameterObjectCreationOperation { Type: ITypeParameterSymbol parameter } && !IsSpecialized(parameter)
            ? EmitUnknownRuntimeCall(creation, [], parameter, block, "type-parameter-new") : null;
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

    private void AllocationMayHappen(IOperation operation, IrBlockId block, string boundary)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, boundary);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, site, null, member, null);
    }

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
