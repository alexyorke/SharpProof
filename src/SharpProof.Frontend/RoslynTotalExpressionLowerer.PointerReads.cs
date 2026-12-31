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

        if (operation.Syntax is ElementAccessExpressionSyntax { ArgumentList.Arguments.Count: 1 })
        {
            var children = operation.ChildOperations.ToArray();
            if (children.Length != 2)
            { return null; }
            if (UnwrapFixedBufferField(children[0]) is { } fixedBuffer)
            { return LowerFixedBufferRead(operation, fixedBuffer, children[1], block, depth); }
            if (CSharpOperationSemantics.IsDataPointerType(children[0].Type))
            { return LowerGeneralPointerElementRead(operation, children[0], children[1], block, depth); }
            return null;
        }

        if (operation.Syntax is PrefixUnaryExpressionSyntax prefix && prefix.IsKind(SyntaxKind.PointerIndirectionExpression) ||
            IsPointerMemberAccessReceiver(operation))
        {
            var children = operation.ChildOperations.ToArray();
            if (children.Length != 1 || !CSharpOperationSemantics.IsDataPointerType(children[0].Type))
            { return null; }
            if (LowerPointerExpression(children[0], block, depth + 1) is not { } lowered)
            { return null; }
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            return EmitUnknownPointerRead(operation, lowered.Continuation);
        }

        return null;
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
        IOperation? pointerOp = null;
        IOperation? indexOp = null;
        IFieldReferenceOperation? fixedBuffer = null;
        if (target.Syntax is ElementAccessExpressionSyntax { ArgumentList.Arguments.Count: 1 })
        {
            var children = target.ChildOperations.ToArray();
            if (children.Length != 2)
            { return null; }
            if (UnwrapFixedBufferField(children[0]) is { } bufferField)
            {
                // Constant in-bounds dynamic-index-free writes are handled
                // by FixedBufferStore above; a constant index here is either
                // already handled or out of bounds, and stays refused.
                if (children[1].ConstantValue.HasValue ||
                    bufferField.Instance is { } bufferInstance && CSharpOperationSemantics.IsDataPointerType(bufferInstance.Type))
                { return null; }
                fixedBuffer = bufferField;
                indexOp = children[1];
            }
            else if (CSharpOperationSemantics.IsDataPointerType(children[0].Type))
            {
                pointerOp = children[0];
                indexOp = children[1];
            }
            else
            { return null; }
        }
        else if (target.Syntax is PrefixUnaryExpressionSyntax prefix &&
            prefix.IsKind(SyntaxKind.PointerIndirectionExpression))
        {
            var children = target.ChildOperations.ToArray();
            if (children.Length != 1 || !CSharpOperationSemantics.IsDataPointerType(children[0].Type))
            { return null; }
            pointerOp = children[0];
        }
        else if (target is IFieldReferenceOperation { Instance: { } instance } fieldTarget &&
            !fieldTarget.Field.IsFixedSizeBuffer)
        {
            var owner = instance;
            while (owner is IParenthesizedOperation ownerParen)
            { owner = ownerParen.Operand; }
            if (owner.Syntax is PrefixUnaryExpressionSyntax deref &&
                deref.IsKind(SyntaxKind.PointerIndirectionExpression))
            {
                var children = owner.ChildOperations.ToArray();
                if (children.Length != 1 || !CSharpOperationSemantics.IsDataPointerType(children[0].Type))
                { return null; }
                pointerOp = children[0];
            }
            else if (IsPointerMemberAccessReceiver(instance))
            {
                // The receiver is an implicit NoneOperation typed as the
                // pointee whose sole child is the pointer operation.
                var instanceChildren = instance.ChildOperations.ToArray();
                pointerOp = instanceChildren.Length == 1 &&
                    CSharpOperationSemantics.IsDataPointerType(instanceChildren[0].Type)
                    ? instanceChildren[0] : instance;
            }
            else
            { return null; }
        }
        else
        { return null; }

        var current = block;
        if (fixedBuffer is not null)
        {
            if (fixedBuffer.Instance is not { } bufferOwner)
            { return null; }
            if (!IsImplicitThis(bufferOwner) &&
                bufferOwner is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                var loweredOwner = LowerBodyValue(bufferOwner, current, depth + 1);
                if (!loweredOwner.Classification.IsExact)
                { return Approximate(operation, loweredOwner.Continuation, loweredOwner.Classification.Abstention); }
                current = loweredOwner.Continuation;
            }
        }
        else
        {
            if (LowerPointerExpression(pointerOp!, current, depth + 1) is not { } loweredPointer)
            { return null; }
            if (!loweredPointer.Classification.IsExact)
            { return Approximate(operation, loweredPointer.Continuation, loweredPointer.Classification.Abstention); }
            current = loweredPointer.Continuation;
        }
        if (indexOp is not null)
        {
            var loweredIndex = LowerBodyValue(indexOp, current, depth + 1);
            if (!loweredIndex.Classification.IsExact)
            { return Approximate(operation, loweredIndex.Continuation, loweredIndex.Classification.Abstention); }
            current = loweredIndex.Continuation;
        }
        var right = LowerBodyValue(assignment.Value, current, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        current = EmitPointerWriteEffects(operation, right.Continuation);
        return new(right.Value, current, FrontendSubsetClassification.Exact);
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
            var current = block;
            foreach (var operand in new[] { binary.LeftOperand, binary.RightOperand })
            {
                if (EvaluatePointerOperand(operand, current, depth + 1) is not { } evaluated)
                { return null; }
                if (!evaluated.Classification.IsExact)
                { return Approximate(operation, evaluated.Continuation, evaluated.Classification.Abstention); }
                current = evaluated.Continuation;
            }
            return EmitUnknownPointerValue(operation, current);
        }

        if (operation is IConversionOperation conversion && conversion.OperatorMethod == null && !conversion.IsTryCast &&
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
            if (EvaluatePointerOperand(conversion.Operand, block, depth + 1) is not { } evaluated)
            { return null; }
            if (!evaluated.Classification.IsExact)
            { return Approximate(operation, evaluated.Continuation, evaluated.Classification.Abstention); }
            return EmitUnknownPointerValue(operation, evaluated.Continuation);
        }

        return null;
    }

    // Evaluates a pointer operand's effects exactly, discarding the pointer
    // value itself (which is not modeled). Falls back to ordinary lowering for
    // pointer-producing calls and similar shapes LowerPointerExpression
    // does not consume.
    private TotalBodyValue? EvaluatePointerOperand(IOperation operand, IrBlockId block, int depth)
    {
        if (CSharpOperationSemantics.IsDataPointerType(operand.Type) &&
            LowerPointerExpression(operand, block, depth) is { } lowered)
        { return lowered; }
        return LowerBodyValue(operand, block, depth);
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

    private TotalBodyValue? LowerGeneralPointerElementRead(IOperation operation, IOperation pointerOp, IOperation indexOp,
        IrBlockId block, int depth)
    {
        if (LowerPointerExpression(pointerOp, block, depth + 1) is not { } loweredPointer)
        { return null; }
        if (!loweredPointer.Classification.IsExact)
        { return Approximate(operation, loweredPointer.Continuation, loweredPointer.Classification.Abstention); }
        var loweredIndex = LowerBodyValue(indexOp, loweredPointer.Continuation, depth + 1);
        if (!loweredIndex.Classification.IsExact)
        { return Approximate(operation, loweredIndex.Continuation, loweredIndex.Classification.Abstention); }
        return EmitUnknownPointerRead(operation, loweredIndex.Continuation);
    }

    private TotalBodyValue? LowerPointerExpression(IOperation pointer, IrBlockId block, int depth)
    {
        Spend?.Invoke();
        if (depth >= 256)
        { return null; }
        switch (pointer)
        {
            case IParenthesizedOperation parenthesized:
                return LowerPointerExpression(parenthesized.Operand, block, depth + 1);
            case ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }:
            case IDefaultValueOperation:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
            case IConversionOperation { OperatorMethod: null } conversion:
                if (conversion.Operand is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } or IDefaultValueOperation)
                { return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact); }
                if (CSharpOperationSemantics.IsDataPointerType(conversion.Operand.Type))
                { return LowerPointerExpression(conversion.Operand, block, depth + 1); }
                if (!CSharpOperationSemantics.IsValueDomain(conversion.Operand.Type))
                { return null; }
                {
                    var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
                    if (!operand.Classification.IsExact)
                    { return operand; }
                    var continuation = operand.Continuation;
                    if (conversion.IsChecked)
                    {
                        continuation = ApplyFaults(conversion,
                            [new(IrExceptionKind.Overflow, Unknown(conversion, continuation))], continuation);
                    }
                    return new(_factory.Boolean(false), continuation, FrontendSubsetClassification.Exact);
                }
            case IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract } binary:
                {
                    var leftIsPointer = CSharpOperationSemantics.IsDataPointerType(binary.LeftOperand.Type);
                    var rightIsPointer = CSharpOperationSemantics.IsDataPointerType(binary.RightOperand.Type);
                    if (leftIsPointer == rightIsPointer)
                    { return null; }
                    var left = leftIsPointer
                        ? LowerPointerExpression(binary.LeftOperand, block, depth + 1)
                        : LowerBodyValue(binary.LeftOperand, block, depth + 1);
                    if (left is not { } loweredLeft)
                    { return null; }
                    if (!loweredLeft.Classification.IsExact)
                    { return loweredLeft; }
                    var right = rightIsPointer
                        ? LowerPointerExpression(binary.RightOperand, loweredLeft.Continuation, depth + 1)
                        : LowerBodyValue(binary.RightOperand, loweredLeft.Continuation, depth + 1);
                    if (right is not { } loweredRight)
                    { return null; }
                    if (!loweredRight.Classification.IsExact)
                    { return loweredRight; }
                    var continuation = loweredRight.Continuation;
                    if (binary.IsChecked)
                    {
                        continuation = ApplyFaults(binary,
                            [new(IrExceptionKind.Overflow, Unknown(binary, continuation))], continuation);
                    }
                    return new(_factory.Boolean(false), continuation, FrontendSubsetClassification.Exact);
                }
            case IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None } field, Instance: { } owner } fieldRef:
                {
                    var current = block;
                    if (!IsImplicitThis(owner) &&
                        owner is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
                    {
                        var loweredOwner = LowerBodyValue(owner, current, depth + 1);
                        if (!loweredOwner.Classification.IsExact)
                        { return loweredOwner; }
                        current = loweredOwner.Continuation;
                        if (owner.Type?.IsReferenceType == true)
                        { current = CheckReceiver(fieldRef, loweredOwner.Value, current); }
                    }
                    return new(_factory.Boolean(false), current, FrontendSubsetClassification.Exact);
                }
            case IFieldReferenceOperation { Field: { IsStatic: true, RefKind: RefKind.None } staticField, Instance: null } staticRef:
                {
                    var ownerType = staticField.ContainingType;
                    if (FieldInitializationFree(staticRef, ownerType) || IsInitializedOwnType(ownerType))
                    { return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact); }
                    if (TakeUnknownOrLeadingInitializer(ownerType, null, includeGuarded: false) is { } initializer)
                    {
                        var initialized = EmitOpaqueCall(staticRef, initializer, [], block, null, IrOpaqueCallEffects.All);
                        return new(_factory.Boolean(false), initialized.Continuation, FrontendSubsetClassification.Exact);
                    }
                    return null;
                }
            case ILocalReferenceOperation { Local.RefKind: RefKind.None }:
            case IParameterReferenceOperation { Parameter.RefKind: RefKind.None }:
            case IFlowCaptureReferenceOperation:
                {
                    // The pointer value itself is not modeled (the caller emits
                    // an unknown read); evaluating the reference has no effects
                    // beyond the read that LowerBodyValue already models.
                    var operand = LowerBodyValue(pointer, block, depth + 1);
                    if (!operand.Classification.IsExact)
                    { return operand; }
                    return new(_factory.Boolean(false), operand.Continuation, FrontendSubsetClassification.Exact);
                }
            case IAddressOfOperation addressOf:
                {
                    // Address-of evaluates its operand location; modeling that
                    // evaluation (receiver/index effects included) and discarding
                    // the resulting address is exact for the unknown read that
                    // follows. Non-value-domain operands stay refused.
                    var children = addressOf.ChildOperations.ToArray();
                    if (children.Length != 1 ||
                        !CSharpOperationSemantics.IsValueDomain(children[0].Type))
                    { return null; }
                    var operand = LowerBodyValue(children[0], block, depth + 1);
                    if (!operand.Classification.IsExact)
                    { return operand; }
                    return new(_factory.Boolean(false), operand.Continuation, FrontendSubsetClassification.Exact);
                }
            default:
                return null;
        }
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

    private static bool IsPointerMemberAccessReceiver(IOperation operation)
    {
        if (!operation.IsImplicit)
        { return false; }
        var syntax = operation.Syntax;
        while (syntax.Parent is ParenthesizedExpressionSyntax parenthesized)
        { syntax = parenthesized; }
        return syntax.Parent is MemberAccessExpressionSyntax memberAccess &&
            memberAccess.IsKind(SyntaxKind.PointerMemberAccessExpression) &&
            memberAccess.Expression == syntax;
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
