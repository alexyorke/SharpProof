using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? TypeParameterConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (conversion.OperatorMethod != null || conversion.Conversion.IsUserDefined || !conversion.IsTryCast && !conversion.Conversion.Exists ||
            conversion.Type is not { } declaredTarget || conversion.Operand.Type is not { } declaredSource ||
            declaredSource is not ITypeParameterSymbol && declaredTarget is not ITypeParameterSymbol &&
                CompilerIdentityBridge.GetNullableUnderlyingType(declaredTarget) is not ITypeParameterSymbol)
        { return null; }
        var source = _context.KnownSourceSpecialization(_context.RuntimeType(declaredSource));
        var target = _context.KnownSourceSpecialization(_context.RuntimeType(declaredTarget));
        if (source == null || target == null || CSharpOperationSemantics.IsPointerType(source) || CSharpOperationSemantics.IsPointerType(target))
        { return null; }
        var bound = !SymbolEqualityComparer.Default.Equals(source, declaredSource) ||
            !SymbolEqualityComparer.Default.Equals(target, declaredTarget);
        var references = source.IsReferenceType && target.IsReferenceType;
        var asks = AsksObject(conversion.Operand, source, target);
        if (bound && (!references || target is IArrayTypeSymbol &&
                !(CSharpOperationSemantics.IsReferenceDomain(target) || CSharpOperationSemantics.IsAdmittedArray(target))) ||
            !AllowOpaqueCalls && !bound)
        { return null; }

        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        var type = _context.Type(declaredTarget);
        var value = operand.Value;
        var current = operand.Continuation;
        if (conversion.Conversion.IsIdentity || source.IsReferenceType && value.Type == type && SymbolEqualityComparer.Default.Equals(source, target))
        { return new(value.Type == type ? value : Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact); }
        var keeps = references &&
            (value.Type == type || _factory.GetTypeInfo(type).Kind != IrTypeKind.Sequence && _factory.CanCast(type, value));
        var sequence = references && !keeps && _factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence;
        if (asks && AllowOpaqueCalls)
        { current = AskObject(conversion, value, current); }
        if (!source.IsReferenceType)
        { AllocationMayHappen(conversion, current, "boxing"); }
        if (conversion.IsTryCast && !keeps && !sequence)
        { return new(Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact); }
        if (conversion.IsTryCast || !conversion.Conversion.IsImplicit)
        {
            var fits = (keeps || sequence) && !asks && !RuntimeTypeRelationsIsOpen(target)
                ? RuntimeTest(value, target, RuntimeTypeRelations.TestKind.Reference) : Unknown(conversion, current);
            if (conversion.IsTryCast)
            {
                return sequence
                    ? ProjectSequence(conversion, type, fits, current)
                    : Capture(conversion, new(_factory.Conditional(fits, _factory.Cast(type, value), _factory.Null(type)),
                        current, FrontendSubsetClassification.Exact));
            }

            var faults = ImmutableArray.CreateBuilder<TotalThrow>();
            var isNull = source.IsReferenceType ? _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)) : null;
            var sourceCanBeNull = !source.IsValueType || CompilerIdentityBridge.GetNullableUnderlyingType(source) != null;
            if (!target.IsReferenceType && CompilerIdentityBridge.GetNullableUnderlyingType(target) == null && sourceCanBeNull)
            {
                var unboxesNull = isNull == null ? Unknown(conversion, current) :
                    target.IsValueType ? isNull : And(isNull, Unknown(conversion, current));
                faults.Add(new(IrExceptionKind.NullReference, unboxesNull));
            }
            faults.Add(new(IrExceptionKind.InvalidCast, isNull == null ? Not(fits) : And(Not(isNull), Not(fits))));
            current = ApplyRule(conversion, new TotalScalarRule(_factory.Boolean(true), faults.ToImmutable(),
                FrontendSubsetClassification.Exact), current).Continuation;
        }
        if (sequence)
        { return ProjectSequence(conversion, type, _factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), current); }
        if (!keeps)
        { return new(Fresh(conversion, type, current), current, FrontendSubsetClassification.Exact); }
        var view = conversion.Conversion.IsImplicit ? _context.BridgeValue(value, type) : _factory.Cast(type, value);
        return Capture(conversion, new(view, current, FrontendSubsetClassification.Exact));
    }

    private bool IsSpecialized(ITypeSymbol type)
    {
        return !SymbolEqualityComparer.Default.Equals(_context.SpecializeSourceType(type), type);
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

    private IrVariableTerm Fresh(IOperation operation, IrTypeId type, IrBlockId block, bool nonNull = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = _context.Temporary(type);
        _builder!.HavocSnapshot(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, [target], nonNull);
        return _factory.Variable(target);
    }

    private IrVariableTerm Unknown(IOperation operation, IrBlockId block, IrTypeId? type = null)
    { return Fresh(operation, type ?? _factory.BooleanType, block); }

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
