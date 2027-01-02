using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? PointerRead(IOperation operation, IrBlockId block, int depth)
        => PointerAccess(operation, block, depth);

    // A write to an untracked address may alias any modeled location.
    // Preserve all effects and an unknown fault on that path.
    private TotalBodyValue? PointerWriteStore(IOperation operation, IrBlockId block, int depth)
        => operation is ISimpleAssignmentOperation { IsRef: false } or
            ICompoundAssignmentOperation or IIncrementOrDecrementOperation
            ? PointerAccess(operation, block, depth, operation)
            : null;

    private TotalBodyValue? PointerAccess(IOperation operation, IrBlockId block, int depth,
        IOperation? mutation = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var assignment = mutation as ISimpleAssignmentOperation;
        var rawTarget = mutation switch
        {
            IAssignmentOperation targetAssignment => targetAssignment.Target,
            IIncrementOrDecrementOperation increment => increment.Target,
            _ => operation
        };
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            rawTarget.Type is not { } valueType || mutation != null && valueType.IsRefLikeType ||
            !CSharpOperationSemantics.IsValueDomain(valueType) ||
            mutation == null && IsPointerReadRefOrWriteTarget(operation))
        { return null; }

        var target = rawTarget;
        if (mutation != null)
        {
            while (target is IParenthesizedOperation or IFieldReferenceOperation
                { Field.IsFixedSizeBuffer: false, Field.ContainingType.IsValueType: true, Instance: not null })
            { target = target is IParenthesizedOperation parent ? parent.Operand : ((IFieldReferenceOperation)target).Instance!; }
        }
        if (PointerAccessOperands(target) is not { } children)
        { return null; }
        if (children.Length == 2 && UnwrapFixedBufferField(children[0]) is { } fixedBuffer)
        { return mutation == null || assignment != null ? LowerFixedBufferAccess(operation, fixedBuffer, children[1], block, depth) : null; }
        if (!CSharpOperationSemantics.IsDataPointerType(children[0].Type))
        { return null; }
        var address = LowerPointerOperands(target, block, depth);
        if (!address.Classification.IsExact)
        { return mutation == null ? address : Approximate(operation, address.Continuation, address.Classification.Abstention); }
        if (mutation == null)
        { return EmitPointerAccess(operation, address.Continuation); }
        if (assignment != null)
        {
            var right = LowerBodyValue(assignment.Value, address.Continuation, depth + 1);
            return right.Classification.IsExact
                ? EmitPointerAccess(operation, right.Continuation, right.Value)
                : right;
        }
        var old = EmitPointerAccess(operation, address.Continuation);
        var next = UpdateValue(operation, old.Value, old.Continuation, depth);
        return next.Classification.IsExact
            ? MutationResult(operation, old.Value, next.Value, EmitPointerAccess(operation, next.Continuation, next.Value).Continuation)
            : next;
    }

    // Evaluate the operands and preserve checked faults before forgetting the computed address value.
    private TotalBodyValue? PointerValue(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (depth >= 256 || !AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation.Type is not { } resultType || !CSharpOperationSemantics.IsValueDomain(resultType))
        { return null; }

        var addressValue = operation switch
        {
            IBinaryOperation { OperatorMethod: null, IsLifted: false,
                OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or
                    BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                    BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual } binary =>
                CSharpOperationSemantics.IsDataPointerType(binary.LeftOperand.Type) ||
                CSharpOperationSemantics.IsDataPointerType(binary.RightOperand.Type),
            IConversionOperation { OperatorMethod: null, IsTryCast: false,
                Conversion: { Exists: true, IsUserDefined: false }, Operand.Type: { } source } =>
                CSharpOperationSemantics.IsDataPointerType(source) && !CSharpOperationSemantics.IsPointerType(resultType) ||
                CSharpOperationSemantics.IsDataPointerType(resultType) && !CSharpOperationSemantics.IsPointerType(source),
            _ => false
        };
        if (!addressValue)
        { return null; }
        var operands = LowerPointerOperands(operation, block, depth);
        return operands.Classification.IsExact
            ? new(Unknown(operation, operands.Continuation, _context.Type(resultType)), operands.Continuation, FrontendSubsetClassification.Exact)
            : operands;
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
        if (operation is IBinaryOperation { IsChecked: true, OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract } ||
            operation is IConversionOperation conversion && (conversion.IsChecked || ConversionChecked(conversion) != false) &&
            !(CSharpOperationSemantics.IsPointerType(conversion.Type) && CSharpOperationSemantics.IsPointerType(conversion.Operand.Type)))
        { block = ApplyFaults(operation, [new(IrExceptionKind.Overflow, Unknown(operation, block))], block); }
        return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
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
        IrTerm? receiver = null;
        if (held != null)
        {
            if (!TryLowerStructPlaceOwner(operation, held.Instance, block, depth, out receiver, out block, out var failure))
            { return failure; }
            receiver = Pin(held.Instance!, receiver!, block);
        }
        else if (!tracked && !IsImplicitThis(instance) &&
            instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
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
            { return EmitPointerAccess(operation, block, value); }
        }
        else if (!inBounds && integer.Kind != IrTypeKind.Integer)
        { return EmitPointerAccess(operation, block); }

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
            _builder.Goto(EmitPointerAccess(operation, oob, value ?? _factory.Boolean(false)).Continuation, site, done);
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

    private TotalBodyValue EmitPointerAccess(IOperation operation, IrBlockId block, IrTerm? value = null)
    {
        var write = value != null;
        var boundary = write ? "pointer-write" : "pointer-read";
        var effects = write ? IrOpaqueCallEffects.All :
            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Throws;
        var resultType = write ? _factory.BooleanType : _context.Type(operation.Type!);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), resultType, true);
        _builder!.Call(block, _context.OpaqueCallSite(operation, effects, boundary), null, member, null);
        var normal = ApplyFaults(operation, [new(IrExceptionKind.Unknown, Unknown(operation, block))], block);
        return new(value ?? Unknown(operation, normal, resultType), normal, FrontendSubsetClassification.Exact);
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
