using System.Numerics;

namespace SharpProof.Smt;

internal sealed partial class BvEncoder(Context context, IrFactory factory, Z3ExpressionOwner owner, bool enableInvariantRelations = false, Func<IrOpaqueTerm, IrValue?>? concreteOpaqueValueProvider = null)
{
    private readonly Dictionary<IrId, Expr> _encoded = (owner is null ? throw new System.ArgumentNullException(nameof(owner)) : (factory is null ? throw new System.ArgumentNullException(nameof(factory)) : (context is null ? throw new System.ArgumentNullException(nameof(context)) : [])));
    private readonly Dictionary<IrVarId, Expr> _variables = [];

    internal void ValidateQuery(VerificationQuery query, SmtQueryResourceMeter meter, CancellationToken cancellationToken)
    {
        var depths = new Dictionary<IrId, int>();
        var pending = new Stack<(IrTerm Term, int Depth)>();
        var children = new Stack<IrTerm>();
        foreach (var assumption in query.Assumptions)
        {
            SmtEncodingDepth.Validate(assumption.Predicate, depths, pending, children, meter, cancellationToken);
        }
        SmtEncodingDepth.Validate(query.Goal.Predicate, depths, pending, children, meter, cancellationToken);
        foreach (var variable in query.ModelVariables)
        {
            GetVariable(variable, meter);
        }
        if (_text != null)
        { EnsureText(meter); }
    }

    internal Expr GetVariable(IrVarId variable, SmtQueryResourceMeter meter)
    {
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        meter.Consume();
        if (_variables.TryGetValue(variable, out var existing))
        {
            return existing;
        }
        var type = factory.GetTypeInfo(factory.GetVariableInfo(variable).Type);
        var name = "v" + _variables.Count.ToString(CultureInfo.InvariantCulture);
        Expr expression = Classify(type) switch
        {
            ScalarEncodingKind.Boolean => owner.Own(context.MkBoolConst(name)),
            ScalarEncodingKind.Integer => owner.Own(context.MkBVConst(name, (uint)type.Width)),
            ScalarEncodingKind.Reference => owner.Own(context.MkConst(name, ReferenceSort)),
            _ => throw new UnsupportedIrEncodingException(),
        };
        _variables.Add(variable, expression);
        return expression;
    }

    internal BoolExpr EncodeBoolean(IrTerm term, SmtQueryResourceMeter meter)
    {
        return Encode(term, meter) as BoolExpr ?? throw new UnsupportedIrEncodingException();
    }

    private Expr Encode(IrTerm term, SmtQueryResourceMeter meter)
    {
        meter.PollCancellation();
        if (_encoded.TryGetValue(term.Id, out var existing))
        {
            return existing;
        }
        meter.Consume();
        var expression = term switch
        {
            IrBooleanTerm boolean => owner.Own(boolean.Value ? context.MkTrue() : context.MkFalse()),
            IrIntegerTerm integer when IsInteger(factory.GetTypeInfo(integer.Type)) =>
                owner.Own(context.MkBV(integer.Bits, (uint)factory.GetTypeInfo(integer.Type).Width)),
            IrVariableTerm variable => GetVariable(variable.Variable, meter),
            IrNullTerm => NullReference,
            IrStringTerm text => EncodeStringLiteral(text, meter),
            IrEmptyArrayTerm empty => EncodeEmptyArray(empty, meter),
            IrLengthTerm length => EncodeLength(Encode(length.Value, meter), meter),
            IrTypeTestTerm test => EncodeTypeTest(test, meter),
            IrSequenceAccessTerm access => EncodeArrayAccess(access, meter),
            IrUnaryTerm or IrBinaryTerm => EncodeOperator(term, meter),
            IrConditionalTerm conditional => owner.Own(context.MkITE(EncodeBoolean(conditional.Condition, meter),
                Encode(conditional.WhenTrue, meter), Encode(conditional.WhenFalse, meter))),
            IrCastTerm cast => EncodeCast(cast, meter),
            IrOpaqueTerm field when IrFieldSites.IsFieldRead(factory, field) => EncodeFieldRead(field, meter),
            IrOpaqueTerm singleton when IrOpaqueCallSite.DefaultComparerValueKind(factory, singleton) != null =>
                EncodeDefaultComparerValue(singleton, meter),
            IrOpaqueTerm relation when _relations != null && IrInvariantRelations.IsRelation(factory, relation) =>
                EncodeRelation(relation, meter),
            _ => throw new UnsupportedIrEncodingException()
        };
        _encoded.Add(term.Id, expression);
        return expression;
    }

    internal Func<IrOpaqueTerm, IrValue?>? ConcreteOpaqueValueProvider { get; } = concreteOpaqueValueProvider;
    private readonly Dictionary<IrMemberId, (IrTypeId Type, Expr Value, IrOpaqueTerm Term)> _defaultComparers = [];
    private readonly List<(IrTypeId Type, Expr Value, IrOpaqueTerm Term)> _defaultComparerOrder = [];

    private Expr EncodeDefaultComparerValue(IrOpaqueTerm term, SmtQueryResourceMeter meter)
    {
        var value = owner.Own(context.MkConst("defaultComparer" + term.Member.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort));
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(value, NullReference)))));
        foreach (var previous in _defaultComparerOrder)
        {
            meter.Consume();
            if (factory.TryGetClosedClassReferenceBase(term.Type, out _) &&
                factory.TryGetClosedClassReferenceBase(previous.Type, out _) && !KnownNominalCompatibility(term.Type, previous.Type, meter))
            { AddDistinctReferenceFact(value, previous.Value); }
        }
        _defaultComparers.Add(term.Member, (term.Type, value, term));
        _defaultComparerOrder.Add((term.Type, value, term));
        return value;
    }

    private readonly Dictionary<IrMemberId, FuncDecl>? _relations = enableInvariantRelations ? [] : null;
    private readonly HashSet<string>? _relationNames = enableInvariantRelations ? new HashSet<string>(StringComparer.Ordinal) : null;
    private readonly List<KeyValuePair<IrMemberId, FuncDecl>> _relationDeclarations = [];
    internal Dictionary<IrMemberId, FuncDecl>? Relations => _relations;
    internal HashSet<string>? RelationNames => _relationNames;
    internal List<KeyValuePair<IrMemberId, FuncDecl>> RelationDeclarations => _relationDeclarations;

    private Expr EncodeRelation(IrOpaqueTerm relation, SmtQueryResourceMeter meter)
    {
        var arguments = relation.Arguments.Select(argument => Encode(argument, meter)).ToImmutableArray();
        var relations = _relations ?? throw new InvalidOperationException("Invariant relations require Relations to be set.");
        if (!relations.TryGetValue(relation.Member, out var declaration))
        {
            var name = "invariant" + relation.Member.Value.ToString(CultureInfo.InvariantCulture);
            declaration = context.MkFuncDecl(name,
                [.. arguments.Select(argument => argument.Sort)], context.BoolSort);
            relations.Add(relation.Member, declaration);
            _relationNames!.Add(name);
            _relationDeclarations.Add(new(relation.Member, declaration));
        }
        return owner.Own(context.MkApp(declaration, arguments));
    }

    private Expr EncodeOperator(IrTerm term, SmtQueryResourceMeter meter)
    {
        if (term is IrUnaryTerm unary)
        {
            var operand = Encode(unary.Operand, meter);
            if (unary.Operator == IrUnaryOperator.Not && operand is BoolExpr boolean)
            { return owner.Own(context.MkNot(boolean)); }
            if (unary.Operator == IrUnaryOperator.Negate && operand is BitVecExpr integer)
            { return owner.Own(context.MkBVNeg(integer)); }
        }
        else if (term is IrBinaryTerm binary)
        {
            if (binary.Content is { } content)
            { return Encode(content, meter); }
            var stringIdentity = binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual &&
                factory.GetTypeInfo(binary.Left.Type).Kind == IrTypeKind.String;
            var left = EncodeStringOperand(binary.Left, stringIdentity, meter);
            var right = EncodeStringOperand(binary.Right, stringIdentity, meter);
            switch (binary.Operator)
            {
                case IrBinaryOperator.StringConcat:
                    return EncodeStringConcat(binary, left, right, meter);
                case IrBinaryOperator.StringEquals:
                    return EncodeStringEquals(left, right, meter);
                case IrBinaryOperator.Equal:
                    return owner.Own(context.MkEq(left, right));
                case IrBinaryOperator.NotEqual:
                    return owner.Own(context.MkNot(owner.Own(context.MkEq(left, right))));
                case IrBinaryOperator.AndAlso when left is BoolExpr a && right is BoolExpr b:
                    return owner.Own(context.MkAnd(a, b));
                case IrBinaryOperator.OrElse when left is BoolExpr a && right is BoolExpr b:
                    return owner.Own(context.MkOr(a, b));
            }
            if (left is BitVecExpr x && right is BitVecExpr y)
            {
                if (binary.Left is IrIntegerTerm { Bits: 0 } && binary.Operator is IrBinaryOperator.Divide or IrBinaryOperator.Remainder)
                {
                    var width = factory.GetTypeInfo(binary.Left.Type).Width;
                    var zero = owner.Own(context.MkBV(0, (uint)width));
                    if (binary.Operator == IrBinaryOperator.Remainder)
                    { return zero; }
                    var mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
                    return owner.Own(context.MkITE(owner.Own(context.MkEq(y, zero)),
                        owner.Own(context.MkBV(mask, (uint)width)), zero));
                }
                var signed = factory.GetTypeInfo(binary.Left.Type).Signed;
                if (binary.Operator is IrBinaryOperator.ShiftLeft or IrBinaryOperator.ShiftRight)
                {
                    var width = factory.GetTypeInfo(binary.Left.Type).Width;
                    if (width is 32 or 64)
                    {
                        var count = owner.Own(context.MkBVAND(y, owner.Own(context.MkBV(width - 1, (uint)width))));
                        return owner.Own(binary.Operator == IrBinaryOperator.ShiftLeft ? context.MkBVSHL(x, count)
                            : signed ? context.MkBVASHR(x, count) : context.MkBVLSHR(x, count));
                    }
                }
                else
                {
                    switch (binary.Operator)
                    {
                        case IrBinaryOperator.Add:
                            return owner.Own(context.MkBVAdd(x, y));
                        case IrBinaryOperator.Subtract:
                            return owner.Own(context.MkBVSub(x, y));
                        case IrBinaryOperator.Multiply:
                            return owner.Own(context.MkBVMul(x, y));
                        case IrBinaryOperator.BitwiseAnd:
                            return owner.Own(context.MkBVAND(x, y));
                        case IrBinaryOperator.BitwiseOr:
                            return owner.Own(context.MkBVOR(x, y));
                        case IrBinaryOperator.BitwiseXor:
                            return owner.Own(context.MkBVXOR(x, y));
                        case IrBinaryOperator.Divide:
                            return owner.Own(signed ? context.MkBVSDiv(x, y) : context.MkBVUDiv(x, y));
                        case IrBinaryOperator.Remainder:
                            return owner.Own(signed ? context.MkBVSRem(x, y) : context.MkBVURem(x, y));
                        case IrBinaryOperator.LessThan:
                            return owner.Own(signed ? context.MkBVSLT(x, y) : context.MkBVULT(x, y));
                        case IrBinaryOperator.LessThanOrEqual:
                            return owner.Own(signed ? context.MkBVSLE(x, y) : context.MkBVULE(x, y));
                        case IrBinaryOperator.GreaterThan:
                            return owner.Own(signed ? context.MkBVSGT(x, y) : context.MkBVUGT(x, y));
                        case IrBinaryOperator.GreaterThanOrEqual:
                            return owner.Own(signed ? context.MkBVSGE(x, y) : context.MkBVUGE(x, y));
                    }
                }
            }
        }
        throw new UnsupportedIrEncodingException();
    }

    private Expr EncodeStringOperand(IrTerm term, bool preserveIdentity, SmtQueryResourceMeter meter)
    {
        return preserveIdentity && UsesEvaluatedStringIdentity(term, meter)
            ? EncodeStringObject(term, meter)
            : Encode(term, meter);
    }

    private static bool UsesEvaluatedStringIdentity(IrTerm root, SmtQueryResourceMeter meter)
    {
        if (root is IrBinaryTerm { Allocation: not 0 })
        { return true; }
        if (root is not IrConditionalTerm)
        { return false; }
        var seen = new HashSet<IrId>();
        var pending = new Stack<IrTerm>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            meter.Consume();
            var current = pending.Pop();
            if (!seen.Add(current.Id))
            { continue; }
            if (current is IrBinaryTerm { Allocation: not 0 })
            { return true; }
            if (current is IrConditionalTerm choice)
            {
                pending.Push(choice.WhenTrue);
                pending.Push(choice.WhenFalse);
            }
        }
        return false;
    }

    private Expr EncodeCast(IrCastTerm cast, SmtQueryResourceMeter meter)
    {
        var source = factory.GetTypeInfo(cast.Operand.Type);
        var target = factory.GetTypeInfo(cast.Type);
        if (cast.Type == factory.ObjectType && source.Kind == IrTypeKind.String)
        { return EncodeStringObject(cast.Operand, meter); }
        if (cast.Type == factory.ObjectType && IsReference(source) ||
            source.Kind == IrTypeKind.Reference && target.Kind is IrTypeKind.Reference or IrTypeKind.String)
        { return Encode(cast.Operand, meter); }
        if (!IsInteger(source) || !IsInteger(target))
        {
            throw new UnsupportedIrEncodingException();
        }
        if (target.Width > source.Width && cast.Operand is IrBinaryTerm sum &&
            EncodeWidenedConstantSum(sum, source, target, meter) is { } widenedSum)
        { return widenedSum; }
        var value = Encode(cast.Operand, meter) as BitVecExpr ?? throw new UnsupportedIrEncodingException();
        if (source.Width == target.Width)
        {
            return value;
        }
        return owner.Own(target.Width < source.Width ? context.MkExtract((uint)target.Width - 1, 0, value)
            : source.Signed ? context.MkSignExt((uint)(target.Width - source.Width), value)
            : context.MkZeroExt((uint)(target.Width - source.Width), value));
    }

    private BitVecExpr? EncodeWidenedConstantSum(IrBinaryTerm sum, IrTypeInfo source, IrTypeInfo target, SmtQueryResourceMeter meter)
    {
        sum = RepositoryParameterGuard.NotNull(sum, nameof(sum));
        IrTerm operand;
        IrIntegerTerm constant;
        if (sum.Operator is IrBinaryOperator.Add or IrBinaryOperator.Subtract && sum.Right is IrIntegerTerm right)
        { (operand, constant) = (sum.Left, right); }
        else if (sum.Operator == IrBinaryOperator.Add && sum.Left is IrIntegerTerm left)
        { (operand, constant) = (sum.Right, left); }
        else
        { return null; }
        var value = Encode(operand, meter) as BitVecExpr ?? throw new UnsupportedIrEncodingException();
        var k = sum.Operator == IrBinaryOperator.Subtract ? -constant.Integer.NumericValue : constant.Integer.NumericValue;
        var extended = owner.Own(source.Signed ? context.MkSignExt((uint)(target.Width - source.Width), value)
            : context.MkZeroExt((uint)(target.Width - source.Width), value));
        var widened = owner.Own(context.MkBVAdd(extended, WideConstant(k)));
        if (k.IsZero)
        { return widened; }
        var minimum = source.Signed ? -(BigInteger.One << (source.Width - 1)) : BigInteger.Zero;
        var maximum = source.Signed ? (BigInteger.One << (source.Width - 1)) - 1 : (BigInteger.One << source.Width) - 1;
        var threshold = owner.Own(context.MkBV(Modulo(k.Sign > 0 ? maximum - k : minimum - k, source.Width).ToString(CultureInfo.InvariantCulture),
            (uint)source.Width));
        var wraps = owner.Own(k.Sign > 0
            ? source.Signed ? context.MkBVSGT(value, threshold) : context.MkBVUGT(value, threshold)
            : source.Signed ? context.MkBVSLT(value, threshold) : context.MkBVULT(value, threshold));
        var span = BigInteger.One << source.Width;
        return (BitVecExpr)owner.Own(context.MkBVAdd(widened, (BitVecExpr)owner.Own(context.MkITE(wraps,
            WideConstant(k.Sign > 0 ? -span : span), WideConstant(BigInteger.Zero)))));

        BitVecExpr WideConstant(BigInteger number)
        {
            return owner.Own(context.MkBV(Modulo(number, target.Width).ToString(CultureInfo.InvariantCulture), (uint)target.Width));
        }

        static BigInteger Modulo(BigInteger number, int width)
        {
            var modulus = BigInteger.One << width;
            var remainder = BigInteger.Remainder(number, modulus);
            return remainder.Sign < 0 ? remainder + modulus : remainder;
        }
    }

    internal static IrValue? CreateValue(IrFactory factory, IrTypeId type, Expr expression)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        var info = factory.GetTypeInfo(type);
        var classification = Classify(info);
        if (classification == ScalarEncodingKind.Boolean)
        {
            return SmtNativeUtilities.CreateBooleanValue(factory, expression);
        }
        if (classification != ScalarEncodingKind.Integer || expression is not BitVecNum integer)
        {
            return null;
        }
        var numeral = SmtNativeUtilities.ReadBitVectorNumeral(integer);
        return numeral is { } value && value.Width == info.Width
            ? factory.CreateIntegerValueFromBits(type, value.Bits) : null;
    }

    private static bool IsInteger(IrTypeInfo type)
    {
        return type.Kind == IrTypeKind.Integer && SmtNativeUtilities.IsSupportedBitVectorWidth(type.Width);
    }

    private enum ScalarEncodingKind
    {
        Boolean,
        Integer,
        Reference,
        Unsupported,
    }

    private static ScalarEncodingKind Classify(IrTypeInfo type)
    {
        return type.Kind == IrTypeKind.Boolean ? ScalarEncodingKind.Boolean
            : IsInteger(type) ? ScalarEncodingKind.Integer
            : IsReference(type) ? ScalarEncodingKind.Reference
            : ScalarEncodingKind.Unsupported;
    }
}

internal static class SmtEncodingDepth
{
    internal static void Validate(IrTerm root, Dictionary<IrId, int> maximumDepths,
        Stack<(IrTerm Term, int Depth)> pending, Stack<IrTerm> children,
        SmtQueryResourceMeter meter, CancellationToken cancellationToken)
    {
        maximumDepths = RepositoryParameterGuard.NotNull(maximumDepths, nameof(maximumDepths));
        pending = RepositoryParameterGuard.NotNull(pending, nameof(pending));
        children = RepositoryParameterGuard.NotNull(children, nameof(children));
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        root = RepositoryParameterGuard.NotNull(root, nameof(root));
        pending.Clear();
        pending.Push((root, 1));
        while (pending.Count != 0)
        {
            meter.Consume();
            cancellationToken.ThrowIfCancellationRequested();
            var (term, depth) = pending.Pop();
            if (depth > 256)
            {
                throw new UnsupportedIrEncodingException();
            }
            if (maximumDepths.TryGetValue(term.Id, out var previous) && previous >= depth)
            {
                continue;
            }
            maximumDepths[term.Id] = depth;
            children.Clear();
            IrTraversal.PushChildren(term, children);
            while (children.Count != 0)
            {
                pending.Push((children.Pop(), depth + 1));
            }
        }
    }
}
