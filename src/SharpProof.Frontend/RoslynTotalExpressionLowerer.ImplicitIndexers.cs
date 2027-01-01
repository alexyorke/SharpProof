using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? ImplicitIndexerRead(IImplicitIndexerReferenceOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            access.Type is not { } resultType || access.Instance.Type is not { } instanceType ||
            instanceType.SpecialType == SpecialType.System_String ||
            !CSharpOperationSemantics.IsValueDomain(resultType) ||
            !CSharpOperationSemantics.IsValueDomain(instanceType) ||
            access.LengthSymbol is not IPropertySymbol { IsStatic: false, Parameters.IsEmpty: true, GetMethod: { } lengthGetter } ||
            IsSharpProofApi(lengthGetter.ContainingNamespace) ||
            MayMutateStructPlace(lengthGetter, access.Instance))
        { return null; }

        var indexerMethod = access.IndexerSymbol switch
        {
            IMethodSymbol { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 2 } sliceMethod => sliceMethod,
            IPropertySymbol { IsStatic: false, Parameters.Length: 1, GetMethod: { } indexerGetter }
                when !(indexerGetter.ReturnsByRef || indexerGetter.ReturnsByRefReadonly) || IsElementValueUse(access) => indexerGetter,
            _ => null
        };
        if (indexerMethod == null || IsSharpProofApi(indexerMethod.ContainingNamespace) ||
            MayMutateStructPlace(indexerMethod, access.Instance))
        { return null; }

        var receiver = LowerBodyValue(access.Instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(access.Instance, receiver);
        block = receiver.Continuation;

        var argValues = ImmutableArray.CreateBuilder<IrTerm>();
        if (!LowerImplicitIndexerArgument(access.Argument, argValues, ref block, depth, out var abstention))
        { return Approximate(access, block, abstention); }

        var compilation = _context.Compilation ?? access.SemanticModel?.Compilation;
        var spanOrMemory = IsFrameworkSpanOrMemory(instanceType, compilation);
        if (!spanOrMemory)
        {
            if (instanceType.IsReferenceType)
            { block = CheckReceiver(access, receiver.Value, block); }
            block = EmitOpaqueCall(access, lengthGetter, [receiver.Value], block, null, IrOpaqueCallEffects.All).Continuation;
        }
        var callArgs = ImmutableArray.CreateBuilder<IrTerm>(argValues.Count + 1);
        callArgs.Add(receiver.Value);
        callArgs.AddRange(argValues);
        var effects = spanOrMemory ? IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws : IrOpaqueCallEffects.All;
        return EmitOpaqueCall(access, indexerMethod, callArgs.MoveToImmutable(), block, null, effects);
    }

    private TotalBodyValue? StringBuilderFromEndStore(ISimpleAssignmentOperation store, IImplicitIndexerReferenceOperation target,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            target is not
            {
                Type.SpecialType: SpecialType.System_Char,
                Argument: IUnaryOperation
                {
                    OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null,
                    Operand.ConstantValue: { HasValue: true, Value: int offset }
                },
                // LengthSymbol is the named role for the receiver length
                // (metadata name Length on System.Text.StringBuilder in
                // System.Private.CoreLib); the StringBuilder gate below pins it.
                LengthSymbol: IPropertySymbol { GetMethod: { } length },
                IndexerSymbol: IPropertySymbol { IsIndexer: true, SetMethod: { } setter }
            } || offset < 0 || !CSharpOperationSemantics.IsBoundFrameworkType(target.Instance.Type, "System.Text.StringBuilder",
                _context.Compilation ?? target.SemanticModel?.Compilation))
        { return null; }
        var receiver = LowerBodyValue(target.Instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(store, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(target.Instance, receiver);
        block = CheckReceiver(target, receiver.Value, receiver.Continuation);
        var count = EmitOpaqueCall(target, length, [receiver.Value], block, null, IrOpaqueCallEffects.Reads);
        var index = Pin(target.Argument, _factory.Binary(IrBinaryOperator.Subtract, count.Value, _factory.Integer(offset)), count.Continuation);
        var value = LowerBodyValue(store.Value, count.Continuation, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(store, value.Continuation, value.Classification.Abstention); }
        return EmitOpaqueCall(store, setter, [receiver.Value, index, value.Value], value.Continuation, value.Value, IrOpaqueCallEffects.All);
    }

    internal bool CanMutateElement(IArrayElementReferenceOperation access, CoreKind use)
    {
        return AllowOpaqueCalls &&
            (use == CoreKind.Store || use == CoreKind.Update &&
                (access.Type?.IsValueType == true || access.Type?.SpecialType == SpecialType.System_String)) &&
            (CSharpOperationSemantics.IsModeledElementAccess(access) || IsAdmittedArrayIndexAccess(access));
    }

    private bool IsAdmittedArrayIndexAccess(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        var compilation = _context.Compilation ?? access.SemanticModel?.Compilation;
        return RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            IsSzArrayIndexShape(access) &&
            CSharpOperationSemantics.IsBoundFrameworkType(access.Indices[0].Type, "System.Index", compilation);
    }

    private bool IsSzArrayIndexShape(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        return AllowOpaqueCalls && access.Indices.Length == 1 &&
            access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true } arrayType &&
            CSharpOperationSemantics.IsValueDomain(arrayType.ElementType);
    }

    private TotalBodyValue LowerElementIndex(IArrayElementReferenceOperation access, IOperation index,
        IrTerm receiver, IrBlockId block, int depth)
    {
        if (_context.PinnedOperand(index) is { } held)
        { return new(held, block, FrontendSubsetClassification.Exact); }
        if (SliceBound(index) is not { } bound || !IsAdmittedArrayIndexAccess(access))
        { return LowerBodyValue(index, block, depth + 1); }

        // A relative coordinate reads Length before evaluating its operand.
        if (bound.FromEnd)
        { block = CheckReceiver(access, receiver, block); }
        var offset = LowerBodyValue(bound.Value, block, depth + 1);
        if (!offset.Classification.IsExact || !bound.FromEnd)
        { return offset; }
        return new(Offset(offset.Value, bound.FromEnd, _factory.Length(receiver)), offset.Continuation, offset.Classification);
    }

    private IrTerm WideIndexOutside(IArrayElementReferenceOperation access, IrTerm receiver, IrTerm position, ref IrBlockId block)
    {
        // The CLR checks the signed native conversion before the null and bounds checks.
        var native = CSharpOperationSemantics.ConvertInteger(_factory, position, _factory.GetOrCreateIntegerType(64, true), true);
        block = ApplyFaults(access, native.Throws, block);
        var index = native.Value;
        var tooWide = Outside(index, _factory.Integer(index.Type, int.MinValue), _factory.Integer(index.Type, int.MaxValue));
        var site = _context.Site(access);
        var checkWidth = _builder!.CreateBlock("native-index:check-width");
        var continuation = _builder.CreateBlock("native-index:converted");
        _builder.Branch(block, site, tooWide, checkWidth, continuation);
        var converted = ApplyFaults(access, [new(IrExceptionKind.Overflow, Unknown(access, checkWidth))], checkWidth);
        _builder.Goto(converted, site, continuation);
        block = continuation;
        var length = _factory.Cast(index.Type, _factory.Length(receiver));
        return Outside(index, _factory.Integer(index.Type, 0),
            _factory.Binary(IrBinaryOperator.Subtract, length, _factory.Integer(index.Type, 1)));
    }

    private bool LowerImplicitIndexerArgument(IOperation argument, ImmutableArray<IrTerm>.Builder destination, ref IrBlockId block,
        int depth, out FrontendAbstention abstention)
    {
        abstention = FrontendAbstention.None;
        if (argument is IRangeOperation range)
        {
            return LowerImplicitIndexerEnd(range.LeftOperand, destination, ref block, depth, out abstention) &&
                LowerImplicitIndexerEnd(range.RightOperand, destination, ref block, depth, out abstention);
        }
        return LowerImplicitIndexerEnd(argument, destination, ref block, depth, out abstention);
    }

    private bool LowerImplicitIndexerEnd(IOperation? end, ImmutableArray<IrTerm>.Builder destination, ref IrBlockId block,
        int depth, out FrontendAbstention abstention)
    {
        abstention = FrontendAbstention.None;
        if (end == null)
        { return true; }
        var source = SliceBound(end) is { } bound ? bound.Value : end;
        var lowered = LowerBodyValue(source, block, depth + 1);
        block = lowered.Continuation;
        if (!lowered.Classification.IsExact)
        {
            abstention = lowered.Classification.Abstention;
            return false;
        }
        destination.Add(Pin(source, lowered.Value, block));
        return true;
    }

    private bool IsWideVectorAccess(IArrayElementReferenceOperation access)
    {
        return IsSzArrayIndexShape(access) &&
            access.Indices[0].Type is { } type &&
            CSharpOperationSemantics.TryGetScalarInteger(type.SpecialType, out var index) && index.BitWidth > 32;
    }

    private bool IsElementValueUse(IOperation access)
    {
        var parent = access.Parent;
        var keepsReference = parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } or
                ISimpleAssignmentOperation { IsRef: true } or IAddressOfOperation ||
            parent is null or IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly);
        return !keepsReference && (access.Type!.IsReferenceType || CSharpOperationSemantics.IsScalar(access.Type) ||
            CSharpOperationSemantics.IsFloatingPoint(access.Type) ||
            parent is null or IArgumentOperation or IReturnOperation ||
            parent is ISimpleAssignmentOperation assignment && assignment.Value == access);
    }

    private static bool IsFrameworkSpanOrMemory(ITypeSymbol type, Compilation? compilation)
    {
        return CSharpOperationSemantics.IsBoundFrameworkType(type, "System.Span`1", compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(type, "System.ReadOnlySpan`1", compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(type, "System.Memory`1", compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(type, "System.ReadOnlyMemory`1", compilation);
    }
}
