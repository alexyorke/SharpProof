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
        { return LowerFixedBufferAccess(operation, fixedBuffer, children[1], block, depth); }
        if (!CSharpOperationSemantics.IsDataPointerType(children[0].Type))
        { return null; }
        var address = LowerPointerOperands(operation, block, depth);
        return address.Classification.IsExact ? EmitUnknownPointerRead(operation, address.Continuation) : address;
    }

    // A write to an untracked address may alias any modeled location.
    // Preserve all effects and an unknown fault on that path.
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
        { return LowerFixedBufferAccess(operation, fixedBuffer, children[1], block, depth); }
        if (!CSharpOperationSemantics.IsDataPointerType(children[0].Type))
        { return null; }
        var address = LowerPointerOperands(target, block, depth);
        if (!address.Classification.IsExact)
        { return Approximate(operation, address.Continuation, address.Classification.Abstention); }
        var right = LowerBodyValue(assignment.Value, address.Continuation, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        return new(right.Value, EmitPointerAccessEffects(operation, right.Continuation), FrontendSubsetClassification.Exact);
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

    private TotalBodyValue? LowerFixedBufferAccess(IOperation operation, IFieldReferenceOperation fieldRef, IOperation indexOp,
        IrBlockId block, int depth)
    {
        var store = operation as ISimpleAssignmentOperation;
        if (fieldRef.Instance is not { } instance || store != null && CSharpOperationSemantics.IsDataPointerType(instance.Type))
        { return null; }
        var size = fieldRef.Field.FixedSize;
        var inBounds = IsConstantInBounds(indexOp, size);
        if (store != null && indexOp.ConstantValue.HasValue && !inBounds)
        { return null; }

        IrVarId storage = default;
        IFieldReferenceOperation? held = null;
        var tracked = store != null && TryUnmodeledStructPlace(instance, out storage, out held);
        var owner = tracked ? held?.Instance : instance;
        IrTerm? receiver = null;
        if (owner != null && !IsImplicitThis(owner) &&
            (held != null || owner is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
        {
            var lowered = LowerBodyValue(owner, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            if (held != null)
            {
                receiver = Pin(owner, lowered.Value, block);
                block = ApplyFaults(operation, CSharpOperationSemantics.FieldWrite(_factory, receiver, receiver).Throws, block);
            }
        }
        var index = LowerBodyValue(indexOp, block, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(operation, index.Continuation, index.Classification.Abstention); }
        block = index.Continuation;
        var integer = _factory.GetTypeInfo(index.Value.Type);
        IrTerm? value = null;
        if (store != null)
        {
            // The right-hand side can change both the receiver and the index.
            if (tracked && !inBounds)
            { index = Pin(indexOp, index); }
            var right = LowerBodyValue(store.Value, block, depth + 1);
            if (!right.Classification.IsExact)
            { return right; }
            if (store.Parent is not IExpressionStatementOperation)
            { right = Pin(store.Value, right); }
            value = right.Value;
            block = right.Continuation;
            if (!tracked || !inBounds && integer.Kind != IrTypeKind.Integer)
            { return new(value, EmitPointerAccessEffects(operation, block), FrontendSubsetClassification.Exact); }
        }
        else if (!inBounds && integer.Kind != IrTypeKind.Integer)
        { return EmitUnknownPointerRead(operation, block); }

        var done = block;
        if (!inBounds)
        {
            var offset = integer.Width < 32 ? _factory.Cast(_factory.IntegerType, index.Value) : index.Value;
            var tooHigh = _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, offset, _factory.Integer(offset.Type, size));
            var outside = integer.Signed
                ? Or(_factory.Binary(IrBinaryOperator.LessThan, offset, _factory.Integer(offset.Type, 0L)), tooHigh)
                : tooHigh;
            var site = _context.Site(operation);
            var oob = _builder!.CreateBlock("fixed-buffer:oob");
            done = _builder.CreateBlock("fixed-buffer:done");
            var inside = store != null ? _builder.CreateBlock("fixed-buffer:store") : done;
            _builder.Branch(block, site, outside, oob, inside);
            _builder.Goto(EmitPointerAccessEffects(operation, oob), site, done);
            block = inside;
        }
        if (store != null)
        {
            StoreUnmodeledStructPlace(store, storage, held, receiver, block);
            if (block != done)
            { _builder!.Goto(block, _context.Site(operation), done); }
        }
        return new(value ?? Unknown(operation, done, _context.Type(operation.Type!)), done, FrontendSubsetClassification.Exact);
    }

    private IrBlockId EmitPointerAccessEffects(IOperation operation, IrBlockId block)
    {
        var write = operation is ISimpleAssignmentOperation;
        var boundary = write ? "pointer-write" : "pointer-read";
        var effects = write ? IrOpaqueCallEffects.All :
            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Throws;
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
