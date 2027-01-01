using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? PointerRead(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation.Type is not { } resultType || !CSharpOperationSemantics.IsValueDomain(resultType) ||
            IsPointerReadRefOrWriteTarget(operation))
        { return null; }

        if (PointerAccessOperands(operation) is not { } children)
        { return null; }
        if (children.Length == 2 && UnwrapFixedBufferField(children[0]) is { } fixedBuffer)
        { return LowerFixedBufferRead(operation, fixedBuffer, children[1], block, depth); }
        if (!CSharpOperationSemantics.IsDataPointerType(children[0].Type))
        { return null; }
        var address = LowerPointerOperands(operation, block, depth);
        return address.Classification.IsExact ? EmitUnknownPointerRead(operation, address.Continuation) : address;
    }

    private TotalBodyValue? FixedBufferStore(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation is not ISimpleAssignmentOperation
            {
                IsRef: false,
                Target: { Kind: OperationKind.None, Syntax: ElementAccessExpressionSyntax { ArgumentList.Arguments.Count: 1 } } target
            } assignment ||
            target.Type is not { } elementType || !CSharpOperationSemantics.IsValueDomain(elementType))
        { return null; }

        var children = target.ChildOperations.ToArray();
        if (children.Length != 2 || UnwrapFixedBufferField(children[0]) is not { } fixedBuffer ||
            !IsConstantInBounds(children[1], fixedBuffer.Field.FixedSize))
        { return null; }

        var holder = fixedBuffer.Instance;
        while (holder is IFieldReferenceOperation nested && IsFieldOfUnmodeledStruct(nested))
        {
            Spend?.Invoke();
            holder = nested.Instance;
        }
        var local = TryStructStorage(holder, out var storage);
        var held = holder as IFieldReferenceOperation;
        if (!local && held is not
            {
                Instance: not null,
                Field: { IsStatic: false, IsVolatile: false, ContainingType.IsReferenceType: true }
            } || held != null && !CSharpOperationSemantics.HasIndependentFieldStorage(held.Field))
        { return null; }

        IrTerm? receiver = null;
        if (!local && !IsImplicitThis(held!.Instance))
        {
            var lowered = LowerBodyValue(held.Instance!, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = lowered.Value;
            var check = CSharpOperationSemantics.FieldWrite(_factory, receiver, receiver);
            block = ApplyFaults(operation, check.Throws, lowered.Continuation);
        }

        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }

        var changed = _context.Temporary(local ? _factory.GetVariableInfo(storage).Type : _context.Type(held!.Type));
        _builder!.Havoc(right.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, changed);
        if (local)
        {
            var assigned = _builder.Assign(right.Continuation, _context.Site(operation), storage, _factory.Variable(changed));
            _builder.Write(right.Continuation, assigned.Operation, IrWriteRegion.Local);
        }
        else
        {
            var region = held!.Instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
            Store(right.Continuation, ReceiverWriteSite(assignment, held.Instance), region, held.Field,
                receiver ?? ImplicitReceiver(held.Instance), _factory.Variable(changed));
        }
        return new(right.Value, right.Continuation, FrontendSubsetClassification.Exact);
    }

    // Writes through a data pointer (and dynamic-index fixed-buffer writes)
    // target memory whose identity is not modeled: evaluating the pointer,
    // index, and assigned value is exact, and the store itself is an opaque
    // boundary with all effects plus variable havoc and an unknown fault, so
    // no aliasing between the pointee and any modeled location is ever
    // claimed. This mirrors Unsafe.Write<T> in dotnet/runtime
    // (System.Private.CoreLib Unsafe.cs): a raw store with no bounds or type
    // protection. Compound and inc/dec writes stay refused.
    private TotalBodyValue? PointerWriteStore(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation is not ISimpleAssignmentOperation { IsRef: false, Target: { } rawTarget } assignment ||
            rawTarget.Type is not { } targetType || targetType.IsRefLikeType ||
            !CSharpOperationSemantics.IsValueDomain(targetType))
        { return null; }

        var target = rawTarget;
        while (target is IParenthesizedOperation parenthesized)
        { target = parenthesized.Operand; }
        if (target is IFieldReferenceOperation { Field.IsFixedSizeBuffer: false, Instance: { } owner })
        {
            target = owner;
            while (target is IParenthesizedOperation parent)
            { target = parent.Operand; }
        }
        if (PointerAccessOperands(target) is not { } children)
        { return null; }
        if (children.Length == 2 && UnwrapFixedBufferField(children[0]) is { } fixedBuffer)
        {
            // FixedBufferStore handles constant in-bounds writes. A constant
            // index must never fall through to the dynamic opaque store.
            if (children[1].ConstantValue.HasValue || fixedBuffer.Instance is not { } bufferOwner ||
                CSharpOperationSemantics.IsDataPointerType(bufferOwner.Type))
            { return null; }
            if (!IsImplicitThis(bufferOwner) &&
                bufferOwner is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                var loweredOwner = LowerBodyValue(bufferOwner, block, depth + 1);
                if (!loweredOwner.Classification.IsExact)
                { return Approximate(operation, loweredOwner.Continuation, loweredOwner.Classification.Abstention); }
                block = loweredOwner.Continuation;
            }
            var index = LowerBodyValue(children[1], block, depth + 1);
            if (!index.Classification.IsExact)
            { return Approximate(operation, index.Continuation, index.Classification.Abstention); }
            block = index.Continuation;
        }
        else
        {
            if (!CSharpOperationSemantics.IsDataPointerType(children[0].Type))
            { return null; }
            var address = LowerPointerOperands(target, block, depth);
            if (!address.Classification.IsExact)
            { return Approximate(operation, address.Continuation, address.Classification.Abstention); }
            block = address.Continuation;
        }
        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        return new(right.Value, EmitPointerWriteEffects(operation, right.Continuation), FrontendSubsetClassification.Exact);
    }

    // Pointer-valued operations (arithmetic, conversions between pointers and
    // integers, relational comparisons): the resulting address/value is not
    // modeled, mirroring Unsafe.Add<T>/Subtract<T> in dotnet/runtime
    // (System.Private.CoreLib Unsafe.cs @9fb4d8ab3172ac096a9470e19d08ff5cb2df73cb),
    // which never dereference for arithmetic. Operands are evaluated exactly
    // and the result is a fresh havoced value with an unknown fault, so no
    // equality, ordering, aliasing, or no-throw claim about pointer
    // arithmetic is ever proven. Compound/inc-dec writes stay refused.
    private TotalBodyValue? PointerValue(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (depth >= 256 || !AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation.Type is not { } resultType)
        { return null; }

        if (operation is IBinaryOperation binary && binary.OperatorMethod == null && !binary.IsLifted)
        {
            var leftPointer = CSharpOperationSemantics.IsDataPointerType(binary.LeftOperand.Type);
            var rightPointer = CSharpOperationSemantics.IsDataPointerType(binary.RightOperand.Type);
            var relational = binary.OperatorKind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual;
            var arithmetic = binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract;
            if ((!leftPointer && !rightPointer) || (!relational && !arithmetic) ||
                arithmetic && leftPointer && rightPointer && binary.OperatorKind == BinaryOperatorKind.Add ||
                relational && resultType.SpecialType != SpecialType.System_Boolean)
            { return null; }
        }
        else if (operation is IConversionOperation conversion && conversion.OperatorMethod == null && !conversion.IsTryCast &&
            !conversion.Conversion.IsUserDefined &&
            conversion.Operand.Type is { } operandType &&
            conversion.Operand is not (ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } or IDefaultValueOperation))
        {
            var operandPointer = CSharpOperationSemantics.IsDataPointerType(operandType);
            var resultPointer = CSharpOperationSemantics.IsDataPointerType(resultType);
            var operandInteger = IsPointerConversionInteger(operandType);
            var resultInteger = IsPointerConversionInteger(resultType);
            if (!(operandPointer && resultInteger) && !(operandInteger && resultPointer))
            { return null; }
        }
        else
        { return null; }

        var operands = LowerPointerOperands(operation, block, depth);
        return operands.Classification.IsExact ? EmitUnknownPointerValue(operation, operands.Continuation) : operands;
    }

    // Only the effects of a discarded address matter. Walk built-in address
    // operations in evaluation order and let ordinary lowering handle every
    // producer, including its call, storage and initialization checks.
    private TotalBodyValue LowerPointerOperands(IOperation operation, IrBlockId block, int depth)
    {
        Spend?.Invoke();
        if (depth >= 256)
        { return Approximate(operation, block, FrontendAbstention.ExpressionDepthLimit); }
        if (operation is IAddressOfOperation addressOf)
        {
            if (!CSharpOperationSemantics.IsValueDomain(addressOf.Reference.Type))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var owner = addressOf.Reference;
            while (owner is IFieldReferenceOperation { Instance: { } instance, Field.ContainingType.IsValueType: true })
            { owner = instance; }
            if (owner is ILocalReferenceOperation local)
            { _context.MarkEscapedAddress(local.Local); }
            else if (owner is IParameterReferenceOperation parameter)
            { _context.MarkEscapedAddress(parameter.Parameter); }
            return LowerBodyValue(addressOf.Reference, block, depth + 1);
        }
        if (operation is IConversionOperation
            { Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } or IDefaultValueOperation })
        { return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact); }
        foreach (var operand in operation.ChildOperations)
        {
            var address = CSharpOperationSemantics.IsDataPointerType(operand.Type) && operand is
                IParenthesizedOperation or IAddressOfOperation or
                IConversionOperation { OperatorMethod: null, Conversion.IsUserDefined: false, IsTryCast: false } or
                IBinaryOperation { OperatorMethod: null, IsLifted: false, OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract };
            var evaluated = address
                ? LowerPointerOperands(operand, block, depth + 1)
                : LowerBodyValue(operand, block, depth + 1);
            if (!evaluated.Classification.IsExact)
            { return Approximate(operation, evaluated.Continuation, evaluated.Classification.Abstention); }
            block = evaluated.Continuation;
        }
        if (operation is IBinaryOperation { IsChecked: true } or
            IConversionOperation { IsChecked: true, Operand.Type.TypeKind: not TypeKind.Pointer })
        { block = ApplyFaults(operation, [new(IrExceptionKind.Overflow, Unknown(operation, block))], block); }
        return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
    }

    // nint/nuint are integral for pointer conversions even though they are
    // outside the scalar-integer lookup used for modeled arithmetic.
    private static bool IsPointerConversionInteger(ITypeSymbol type)
    {
        return CSharpOperationSemantics.TryGetScalarInteger(
            CSharpOperationSemantics.ScalarSpecialType(type), out _) ||
            type.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
    }

    private IrBlockId EmitPointerWriteEffects(IOperation operation, IrBlockId block)
    {
        const string boundary = "pointer-write";
        var site = _context.Site(operation);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, boundary), null, member, null);
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
    }

    private TotalBodyValue? LowerFixedBufferRead(IOperation operation, IFieldReferenceOperation fieldRef, IOperation indexOp,
        IrBlockId block, int depth)
    {
        if (fieldRef.Instance is not { } instance)
        { return null; }
        var current = block;
        if (!IsImplicitThis(instance) &&
            instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            var loweredInstance = LowerBodyValue(instance, current, depth + 1);
            if (!loweredInstance.Classification.IsExact)
            { return Approximate(operation, loweredInstance.Continuation, loweredInstance.Classification.Abstention); }
            current = loweredInstance.Continuation;
        }
        var index = LowerBodyValue(indexOp, current, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(operation, index.Continuation, index.Classification.Abstention); }
        current = index.Continuation;

        var size = fieldRef.Field.FixedSize;
        if (IsConstantInBounds(indexOp, size))
        { return new(Unknown(operation, current, _context.Type(operation.Type!)), current, FrontendSubsetClassification.Exact); }

        if (indexOp.Type is { } indexType &&
            CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(indexType), out var integer) &&
            _factory.GetTypeInfo(index.Value.Type).Kind == IrTypeKind.Integer)
        {
            var limit = integer.IsSigned
                ? _factory.Integer(index.Value.Type, size)
                : _factory.Integer(index.Value.Type, (ulong)size);
            var tooHigh = _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index.Value, limit);
            var outside = integer.IsSigned
                ? Or(_factory.Binary(IrBinaryOperator.LessThan, index.Value, _factory.Integer(index.Value.Type, 0L)), tooHigh)
                : tooHigh;
            var site = _context.Site(operation);
            var oob = _builder!.CreateBlock("fixed-buffer:oob");
            var done = _builder.CreateBlock("fixed-buffer:done");
            _builder.Branch(current, site, outside, oob, done);
            var oobContinuation = EmitPointerReadEffects(operation, oob);
            _builder.Goto(oobContinuation, site, done);
            return new(Unknown(operation, done, _context.Type(operation.Type!)), done, FrontendSubsetClassification.Exact);
        }

        return EmitUnknownPointerRead(operation, current);
    }

    private IrBlockId EmitPointerReadEffects(IOperation operation, IrBlockId block)
    {
        const string boundary = "pointer-read";
        const IrOpaqueCallEffects effects = IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Throws;
        var site = _context.Site(operation);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, _context.OpaqueCallSite(operation, effects, boundary), null, member, null);
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
    }

    private TotalBodyValue EmitUnknownPointerRead(IOperation operation, IrBlockId block)
    { return EmitUnknownPointerResult(operation, block, "pointer-read"); }

    private TotalBodyValue EmitUnknownPointerValue(IOperation operation, IrBlockId block)
    { return EmitUnknownPointerResult(operation, block, "pointer-value"); }

    private TotalBodyValue EmitUnknownPointerResult(IOperation operation, IrBlockId block, string boundary)
    {
        const IrOpaqueCallEffects effects = IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Throws;
        var site = _context.Site(operation);
        var resultType = _context.Type(operation.Type!);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), resultType, true);
        _builder!.Call(block, _context.OpaqueCallSite(operation, effects, boundary), null, member, null);
        var throws = _context.Temporary(_factory.BooleanType);
        var target = _context.Temporary(resultType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, [throws, target]);
        var normal = ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
        return new(_factory.Variable(target), normal, FrontendSubsetClassification.Exact);
    }

    private static IOperation[]? PointerAccessOperands(IOperation operation)
    {
        var syntax = operation.Syntax;
        var indexed = syntax is ElementAccessExpressionSyntax { ArgumentList.Arguments.Count: 1 };
        if (!indexed && (syntax is not PrefixUnaryExpressionSyntax prefix || !prefix.IsKind(SyntaxKind.PointerIndirectionExpression)))
        {
            if (!operation.IsImplicit)
            { return null; }
            while (syntax.Parent is ParenthesizedExpressionSyntax parenthesized)
            { syntax = parenthesized; }
            if (syntax.Parent is not MemberAccessExpressionSyntax memberAccess ||
                !memberAccess.IsKind(SyntaxKind.PointerMemberAccessExpression) || memberAccess.Expression != syntax)
            { return null; }
        }
        var children = operation.ChildOperations.ToArray();
        return children.Length == (indexed ? 2 : 1) ? children : null;
    }

    private static IFieldReferenceOperation? UnwrapFixedBufferField(IOperation operation)
    {
        var current = operation;
        while (current is IParenthesizedOperation or IConversionOperation { OperatorMethod: null, Conversion.IsImplicit: true })
        {
            current = current is IParenthesizedOperation p ? p.Operand : ((IConversionOperation)current).Operand;
        }
        return current is IFieldReferenceOperation { Field: { IsFixedSizeBuffer: true, FixedSize: > 0 } } field ? field : null;
    }

    private static bool IsConstantInBounds(IOperation indexOp, int fixedSize)
    {
        if (!indexOp.ConstantValue.HasValue)
        { return false; }
        return indexOp.ConstantValue.Value switch
        {
            sbyte v => v >= 0 && v < fixedSize,
            byte v => v < fixedSize,
            short v => v >= 0 && v < fixedSize,
            ushort v => v < fixedSize,
            int v => v >= 0 && v < fixedSize,
            uint v => v < (uint)fixedSize,
            long v => v >= 0 && v < fixedSize,
            ulong v => v < (ulong)fixedSize,
            _ => false
        };
    }

    private bool IsPointerReadRefOrWriteTarget(IOperation operation)
    {
        var parent = operation.Parent;
        if (parent is IAssignmentOperation assignment && assignment.Target == operation ||
            parent is IIncrementOrDecrementOperation or IAddressOfOperation ||
            parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } ||
            parent is ISimpleAssignmentOperation { IsRef: true } ||
            parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } } ||
            operation.Syntax.Parent is RefExpressionSyntax)
        { return true; }
        if (parent is null or IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly))
        { return true; }
        if (parent is IFieldReferenceOperation field && field.Instance == operation &&
            IsPointerReadRefOrWriteTarget(field))
        { return true; }
        if (parent is IPropertyReferenceOperation prop && prop.Instance == operation &&
            (IsPointerReadRefOrWriteTarget(prop) ||
                prop.Property.GetMethod is not { IsReadOnly: true } && !prop.Property.ContainingType.IsReadOnly))
        { return true; }
        if (parent is IInvocationOperation invocation && invocation.Instance == operation &&
            !invocation.TargetMethod.IsReadOnly && !invocation.TargetMethod.ContainingType.IsReadOnly)
        { return true; }
        return false;
    }
}
