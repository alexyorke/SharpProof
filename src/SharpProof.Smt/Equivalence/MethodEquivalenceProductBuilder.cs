namespace SharpProof.Smt;

internal sealed class MethodEquivalenceSideEncoding
{
    internal MethodEquivalenceSideEncoding(
        ImmutableArray<Assumption> facts,
        IrTerm precondition,
        bool hasPrecondition,
        IrTerm normalCompletion,
        IrTerm? returnValue,
        IrTerm exceptionKind)
    {
        Facts = facts;
        Precondition = precondition;
        HasPrecondition = hasPrecondition;
        NormalCompletion = normalCompletion;
        ReturnValue = returnValue;
        ExceptionKind = exceptionKind;
    }

    internal ImmutableArray<Assumption> Facts { get; }
    internal IrTerm Precondition { get; }
    internal bool HasPrecondition { get; }
    internal IrTerm NormalCompletion { get; }
    internal IrTerm? ReturnValue { get; }
    internal IrTerm ExceptionKind { get; }
}

internal sealed class MethodEquivalenceProductPlan
{
    internal MethodEquivalenceProductPlan(
        IrFactory factory,
        ImmutableArray<IrVarId> sharedInputs,
        ImmutableArray<IrVarId> modelVariables,
        MethodEquivalenceSideEncoding left,
        MethodEquivalenceSideEncoding right,
        IrTypeId? returnType)
    {
        Factory = factory;
        SharedInputs = sharedInputs;
        ModelVariables = modelVariables;
        Left = left;
        Right = right;
        ReturnType = returnType;
    }

    internal IrFactory Factory { get; }
    internal ImmutableArray<IrVarId> SharedInputs { get; }
    internal ImmutableArray<IrVarId> ModelVariables { get; }
    internal MethodEquivalenceSideEncoding Left { get; }
    internal MethodEquivalenceSideEncoding Right { get; }
    internal IrTypeId? ReturnType { get; }
}

internal sealed class MethodEquivalenceProductBuilder
{
    private const int MaximumWork = IrSymbolicPathEncoder.MaximumSteps * 256;

    private readonly IrFactory _productFactory = new();
    private readonly List<IrVarId> _modelVariables = [];
    private readonly CancellationToken _cancellationToken;
    private int _remainingWork = MaximumWork;

    private MethodEquivalenceProductBuilder(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
    }

    internal static bool TryBuild(
        MethodEquivalenceInput left,
        MethodEquivalenceInput right,
        CancellationToken cancellationToken,
        out MethodEquivalenceProductPlan? plan,
        out AbstentionReason failureReason)
    {
        left = ArgumentNullGuard.NotNull(left, nameof(left));
        right = ArgumentNullGuard.NotNull(right, nameof(right));
        cancellationToken.ThrowIfCancellationRequested();

        plan = null;
        if (left.IsBodyAbstraction || right.IsBodyAbstraction)
        {
            failureReason = AbstentionReason.UnsupportedEncoding;
            return false;
        }

        if (left.HasReceiver != right.HasReceiver ||
            left.Parameters.Length != right.Parameters.Length ||
            (left.Result.HasValue != right.Result.HasValue))
        {
            failureReason = AbstentionReason.UnsupportedEncoding;
            return false;
        }

        var builder = new MethodEquivalenceProductBuilder(cancellationToken);
        try
        {
            var sharedInputs = ImmutableArray.CreateBuilder<IrVarId>(left.Parameters.Length);
            for (var index = 0; index < left.Parameters.Length; index++)
            {
                builder.Spend();
                var leftType = left.Factory.GetVariableInfo(left.Parameters[index].Entry).Type;
                var rightType = right.Factory.GetVariableInfo(right.Parameters[index].Entry).Type;
                if (!builder.TryMapCommonType(left.Factory, leftType, right.Factory, rightType, out var commonType))
                {
                    failureReason = AbstentionReason.UnsupportedEncoding;
                    return false;
                }

                var shared = builder._productFactory.CreateVariable(
                    "eq:param:" + index.ToString(CultureInfo.InvariantCulture),
                    commonType);
                builder._modelVariables.Add(shared);
                sharedInputs.Add(shared);
            }

            IrTypeId? commonReturnType = null;
            if (left.Result is { } leftResult && right.Result is { } rightResult)
            {
                var leftReturnType = left.Factory.GetVariableInfo(leftResult).Type;
                var rightReturnType = right.Factory.GetVariableInfo(rightResult).Type;
                if (!builder.TryMapCommonType(left.Factory, leftReturnType, right.Factory, rightReturnType, out var mappedReturn))
                {
                    failureReason = AbstentionReason.UnsupportedEncoding;
                    return false;
                }

                commonReturnType = mappedReturn;
            }

            var sharedInputArray = sharedInputs.MoveToImmutable();
            if (!builder.TryEncodeSide("left", left, sharedInputArray, commonReturnType, out var leftEncoding) ||
                !builder.TryEncodeSide("right", right, sharedInputArray, commonReturnType, out var rightEncoding))
            {
                failureReason = AbstentionReason.UnsupportedEncoding;
                return false;
            }

            plan = new MethodEquivalenceProductPlan(
                builder._productFactory,
                sharedInputArray,
                [.. builder._modelVariables.Distinct()],
                leftEncoding!,
                rightEncoding!,
                commonReturnType);
            failureReason = default;
            return true;
        }
        catch (IrSymbolicPathEncoder.ConstructionLimitException)
        {
            failureReason = AbstentionReason.ResourceLimit;
            return false;
        }
    }

    private bool TryEncodeSide(
        string prefix,
        MethodEquivalenceInput input,
        ImmutableArray<IrVarId> sharedInputs,
        IrTypeId? commonReturnType,
        out MethodEquivalenceSideEncoding? encoding)
    {
        encoding = null;
        var sourceFactory = input.Factory;
        var program = input.Program;
        if (program.Blocks.Length == 0 || program.Blocks.Length > IrSymbolicPathEncoder.MaximumSteps)
        {
            return false;
        }

        var sideOp = _productFactory.CreateOperation(prefix + ":eq");
        var facts = ImmutableArray.CreateBuilder<Assumption>();
        var encoder = new IrSymbolicPathEncoder(_productFactory, prefix, _remainingWork, _cancellationToken,
            (predicate, site, _) => facts.Add(new Assumption(_productFactory, predicate, new LoweredJustification(site))),
            recordModelVariable: variable => _modelVariables.Add(variable), fixedSite: sideOp);

        var order = IrBlockOrder.TryCreateAcyclicOrder(
            program,
            amount => { encoder.Spend(amount); return true; },
            out var orderFailure);
        if (orderFailure != IrAcyclicOrderFailure.None || order.IsDefault)
        {
            return false;
        }

        encoder.CountInstructions(program, order);

        var inputBindings = new Dictionary<IrVarId, IrTerm>();
        var initialState = new Dictionary<IrVarId, IrTerm>();

        for (var index = 0; index < input.Parameters.Length; index++)
        {
            encoder.Spend();
            var sharedTerm = _productFactory.Variable(sharedInputs[index]);
            var parameter = input.Parameters[index];
            inputBindings[parameter.Entry] = sharedTerm;
            inputBindings[parameter.Current] = sharedTerm;
            initialState[parameter.Entry] = sharedTerm;
            initialState[parameter.Current] = sharedTerm;
        }

        IrTerm precondition = _productFactory.Boolean(true);
        foreach (var clause in input.Requires)
        {
            encoder.Spend();
            if (!TryImportTerm(sourceFactory, clause.Safe, inputBindings, out var safeTerm) ||
                !TryImportTerm(sourceFactory, clause.Value, inputBindings, out var valueTerm))
            {
                return false;
            }

            precondition = encoder.And(precondition, encoder.And(safeTerm!, valueTerm!));
        }

        encoder.SeedEntry(program.Entry, initialState);

        var returns = new List<(IrTerm Reach, IrTerm? Value)>();
        var exceptions = new List<(IrTerm Reach, IrTerm Kind)>();

        for (var blockIndex = 0; blockIndex < order.Length; blockIndex++)
        {
            encoder.Spend();
            var blockId = order[blockIndex];
            if (!encoder.TryGetPredecessors(blockId, out var predecessors))
            {
                continue;
            }

            var block = program.GetBlock(blockId);
            var reach = encoder.EnterBlock(predecessors, sideOp);
            var state = encoder.MergeStates(predecessors, sideOp);
            var pendingException = encoder.MergePendingExceptions(predecessors, sideOp);

            foreach (var instruction in block.Instructions)
            {
                encoder.Spend();
                if (encoder.TryEncodeTerminator(instruction, reach, state, pendingException,
                    (term, s) => TryImportTerm(sourceFactory, term, s, out var imported) ? imported : null,
                    static thrown => (int)thrown.ExceptionKind, (r, k) => exceptions.Add((r, k)), out var ok))
                { if (!ok) { return false; } continue; }

                switch (instruction)
                {
                    case IrAssignInstruction assign:
                        if (!TryImportTerm(sourceFactory, assign.Value, state, out var assignedValue))
                        {
                            return false;
                        }

                        var targetType = sourceFactory.GetVariableInfo(assign.Target).Type;
                        if (!TryMapType(sourceFactory, targetType, out var mappedTargetType) ||
                            assignedValue!.Type != mappedTargetType)
                        {
                            return false;
                        }

                        if (IsInlineable(assignedValue))
                        {
                            state[assign.Target] = assignedValue;
                        }
                        else
                        {
                            var assignedVar = encoder.Fresh(mappedTargetType, "var");
                            var equation = encoder.Equal(assignedVar, assignedValue);
                            encoder.EmitFact(IsTotalTerm(assignedValue) ? equation : encoder.Guard(reach, equation), sideOp, "var");
                            state[assign.Target] = assignedVar;
                        }
                        break;

                    case IrHavocInstruction havoc:
                        if (havoc.HavocKind != IrHavocKind.Variables || havoc.Origin != IrHavocOrigin.Input)
                        {
                            return false;
                        }

                        foreach (var variable in havoc.Variables)
                        {
                            encoder.Spend();
                            if (!inputBindings.TryGetValue(variable, out var boundInput))
                            {
                                return false;
                            }

                            state[variable] = boundInput;
                        }
                        break;

                    case IrWriteInstruction write:
                        if (write.Region != IrWriteRegion.Local)
                        {
                            return false;
                        }
                        break;

                    case IrReturnInstruction returned:
                        IrTerm? returnedValue = null;
                        if (returned.Value is { } expr &&
                            !TryImportTerm(sourceFactory, expr, state, out returnedValue))
                        {
                            return false;
                        }

                        if (commonReturnType is { } expectedReturnType
                            ? returnedValue is null || returnedValue.Type != expectedReturnType
                            : returnedValue is not null)
                        {
                            return false;
                        }

                        returns.Add((reach, returnedValue));
                        break;

                    default:
                        return false;
                }
            }
        }

        var normalCompletion = encoder.CompleteNormalPaths(returns.Select(static r => r.Reach), sideOp);

        IrTerm? returnTerm = null;
        if (commonReturnType is { } retType)
        {
            var resultVar = encoder.Fresh(retType, "result");
            foreach (var ret in returns)
            {
                encoder.EmitFact(encoder.Guard(ret.Reach, encoder.Equal(resultVar, ret.Value!)), sideOp, "result");
            }
            returnTerm = resultVar;
        }

        var exceptionKindVar = encoder.Fresh(_productFactory.IntegerType, "exc_kind");
        foreach (var exc in exceptions)
        {
            encoder.EmitFact(encoder.Guard(exc.Reach, encoder.Equal(exceptionKindVar, exc.Kind)), sideOp, "exc_kind");
        }

        _remainingWork = encoder.RemainingWork;
        encoding = new MethodEquivalenceSideEncoding(
            facts.ToImmutable(),
            precondition,
            !input.Requires.IsEmpty,
            normalCompletion,
            returnTerm,
            exceptionKindVar);
        return true;
    }

    private bool TryImportTerm(
        IrFactory sourceFactory,
        IrTerm term,
        Dictionary<IrVarId, IrTerm> state,
        out IrTerm? imported)
    {
        Spend();
        imported = null;
        switch (term)
        {
            case IrBooleanTerm boolean:
                imported = _productFactory.Boolean(boolean.Value);
                return true;

            case IrIntegerTerm integer:
                if (!TryMapType(sourceFactory, integer.Type, out var intType))
                {
                    return false;
                }
                imported = _productFactory.IntegerBits(intType, integer.Bits);
                return true;

            case IrStringTerm text:
                imported = _productFactory.String(sourceFactory.GetString(text.Value));
                return true;

            case IrNullTerm nullTerm:
                if (!TryMapType(sourceFactory, nullTerm.Type, out var nullType))
                {
                    return false;
                }
                imported = _productFactory.Null(nullType);
                return true;

            case IrEmptyArrayTerm empty:
                if (!TryMapType(sourceFactory, empty.Type, out var emptyType))
                {
                    return false;
                }
                imported = _productFactory.EmptyArray(emptyType);
                return true;

            case IrVariableTerm variable:
                return state.TryGetValue(variable.Variable, out imported);

            case IrUnaryTerm unary:
                if (!TryImportTerm(sourceFactory, unary.Operand, state, out var operand))
                {
                    return false;
                }
                imported = _productFactory.Unary(unary.Operator, operand!);
                return true;

            case IrBinaryTerm binary:
                if (binary.Content is { } content)
                {
                    return TryImportTerm(sourceFactory, content, state, out imported);
                }
                if (!TryImportTerm(sourceFactory, binary.Left, state, out var left) ||
                    !TryImportTerm(sourceFactory, binary.Right, state, out var right))
                {
                    return false;
                }
                imported = SimplifyBinary(binary.Operator, left!, right!);
                return true;

            case IrConditionalTerm conditional:
                if (!TryImportTerm(sourceFactory, conditional.Condition, state, out var cond) ||
                    !TryImportTerm(sourceFactory, conditional.WhenTrue, state, out var whenTrue) ||
                    !TryImportTerm(sourceFactory, conditional.WhenFalse, state, out var whenFalse))
                {
                    return false;
                }
                imported = _productFactory.Conditional(cond!, whenTrue!, whenFalse!);
                return true;

            case IrCastTerm cast:
                if (!TryMapType(sourceFactory, cast.Type, out var castTargetType) ||
                    !TryImportTerm(sourceFactory, cast.Operand, state, out var castOperand))
                {
                    return false;
                }
                imported = _productFactory.Cast(castTargetType, castOperand!);
                return true;

            case IrLengthTerm length:
                if (!TryImportTerm(sourceFactory, length.Value, state, out var lengthOperand))
                {
                    return false;
                }
                imported = _productFactory.Length(lengthOperand!);
                return true;

            case IrSequenceAccessTerm access:
                if (!TryImportTerm(sourceFactory, access.Sequence, state, out var sequence) ||
                    !TryImportTerm(sourceFactory, access.Index, state, out var accessIndex))
                {
                    return false;
                }
                imported = _productFactory.SequenceAccess(sequence!, accessIndex!);
                return true;

            default:
                return false;
        }
    }

    private bool TryMapCommonType(
        IrFactory leftFactory,
        IrTypeId leftType,
        IrFactory rightFactory,
        IrTypeId rightType,
        out IrTypeId mapped)
    {
        mapped = default;
        var leftInfo = leftFactory.GetTypeInfo(leftType);
        var rightInfo = rightFactory.GetTypeInfo(rightType);
        if (leftInfo.Kind != rightInfo.Kind ||
            leftInfo.Width != rightInfo.Width ||
            leftInfo.Signed != rightInfo.Signed)
        {
            return false;
        }

        if (leftInfo.Kind == IrTypeKind.Sequence)
        {
            if (leftInfo.ElementType is not { } leftElem || rightInfo.ElementType is not { } rightElem ||
                !TryMapCommonType(leftFactory, leftElem, rightFactory, rightElem, out var mappedElem))
            {
                return false;
            }

            mapped = _productFactory.GetOrCreateSequenceType(mappedElem);
            return true;
        }

        return TryMapType(leftFactory, leftType, out mapped);
    }

    private bool TryMapType(IrFactory sourceFactory, IrTypeId sourceType, out IrTypeId mapped)
    {
        mapped = default;
        var info = sourceFactory.GetTypeInfo(sourceType);
        switch (info.Kind)
        {
            case IrTypeKind.Boolean:
                mapped = _productFactory.BooleanType;
                return true;

            case IrTypeKind.Integer when SmtNativeUtilities.IsSupportedBitVectorWidth(info.Width):
                mapped = _productFactory.GetOrCreateIntegerType(info.Width, info.Signed);
                return true;

            case IrTypeKind.String:
                mapped = _productFactory.StringType;
                return true;

            case IrTypeKind.Sequence when info.ElementType is { } elementType:
                if (!TryMapType(sourceFactory, elementType, out var mappedElement))
                {
                    return false;
                }
                mapped = _productFactory.GetOrCreateSequenceType(mappedElement);
                return true;

            default:
                return false;
        }
    }

    private IrTerm SimplifyBinary(IrBinaryOperator op, IrTerm left, IrTerm right)
    {
        if (op == IrBinaryOperator.Add)
        {
            if (right is IrIntegerTerm { Bits: 0 })
            {
                return left;
            }
            if (left is IrIntegerTerm { Bits: 0 })
            {
                return right;
            }
        }
        else if (op == IrBinaryOperator.Subtract)
        {
            if (right is IrIntegerTerm { Bits: 0 })
            {
                return left;
            }
        }
        else if (op == IrBinaryOperator.Multiply)
        {
            if (right is IrIntegerTerm { Bits: 1 })
            {
                return left;
            }
            if (left is IrIntegerTerm { Bits: 1 })
            {
                return right;
            }
        }

        return _productFactory.Binary(op, left, right);
    }

    private static bool IsInlineable(IrTerm term)
    {
        return IsAtom(term) ||
            term is IrBinaryTerm { Operator: IrBinaryOperator.Divide or IrBinaryOperator.Remainder or IrBinaryOperator.Multiply } binary &&
                IsAtom(binary.Left) && IsAtom(binary.Right);
    }

    private static bool IsAtom(IrTerm term)
    {
        return term is IrVariableTerm or IrBooleanTerm or IrIntegerTerm or IrNullTerm or IrEmptyArrayTerm;
    }

    private static bool IsTotalTerm(IrTerm term)
    {
        return !IrTraversal.Any(term, static node => node switch
        {
            IrBinaryTerm { Operator: IrBinaryOperator.Divide or IrBinaryOperator.Remainder or IrBinaryOperator.StringConcat } => true,
            IrLengthTerm or IrSequenceAccessTerm or IrOpaqueTerm or IrTypeTestTerm => true,
            _ => false
        });
    }

    private void Spend(int amount = 1)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _remainingWork -= amount;
        if (_remainingWork < 0)
        {
            throw new IrSymbolicPathEncoder.ConstructionLimitException();
        }
    }
}
