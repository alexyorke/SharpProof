using System.Numerics;

namespace SharpProof.Smt;

// This encoder owns one query. Its solver never sees bit-vector selectors,
// reference facts or assertions from earlier calls. Integer values are the
// signed or unsigned representatives of their CLR bit patterns.
internal sealed class LinearQueryEncoder
{
    private readonly Context _context;
    private readonly IrFactory _factory;
    private readonly Z3ExpressionOwner _owner;
    private readonly SmtQueryResourceMeter _meter;
    private readonly Dictionary<IrVarId, Expr> _variables = [];
    private readonly Dictionary<IrId, Expr> _terms = [];
    private readonly List<BoolExpr> _bounds = [];

    internal LinearQueryEncoder(Context context, IrFactory factory, Z3ExpressionOwner owner, SmtQueryResourceMeter meter)
    {
        _context = ArgumentNullGuard.NotNull(context, nameof(context));
        _factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        _owner = ArgumentNullGuard.NotNull(owner, nameof(owner));
        _meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
    }

    internal IReadOnlyList<BoolExpr> Bounds => _bounds;

    internal BoolExpr? Predicate(IrTerm term)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        return Encode(term) as BoolExpr;
    }

    private Expr? Encode(IrTerm term)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        _meter.Consume();
        if (_terms.TryGetValue(term.Id, out var known))
        { return known; }
        var value = term switch
        {
            IrBooleanTerm boolean => _owner.Own(_context.MkBool(boolean.Value)),
            IrIntegerTerm integer => Number(integer.Integer.NumericValue),
            IrVariableTerm variable => Variable(variable),
            IrUnaryTerm { Operator: IrUnaryOperator.Not } unary when Encode(unary.Operand) is BoolExpr operand =>
                _owner.Own(_context.MkNot(operand)),
            IrUnaryTerm { Operator: IrUnaryOperator.Negate } unary when Encode(unary.Operand) is IntExpr operand =>
                Wrap(_owner.Own(_context.MkUnaryMinus(operand)), unary.Type),
            IrCastTerm cast when Encode(cast.Operand) is IntExpr operand => Wrap(operand, cast.Type),
            IrBinaryTerm binary => Binary(binary),
            _ => null
        };
        if (value != null)
        { _terms.Add(term.Id, value); }
        return value;
    }

    private Expr? Variable(IrVariableTerm variable)
    {
        variable = ArgumentNullGuard.NotNull(variable, nameof(variable));
        // IrFactory interns each variable as a single term. Encode already
        // checked the term cache before dispatching here.
        var type = _factory.GetTypeInfo(variable.Type);
        var name = "l" + _variables.Count.ToString(CultureInfo.InvariantCulture);
        if (type.Kind == IrTypeKind.Boolean)
        {
            var flag = _owner.Own(_context.MkBoolConst(name));
            _variables.Add(variable.Variable, flag);
            return flag;
        }
        if (type.Kind != IrTypeKind.Integer || type.Width == 0)
        { return null; }
        var value = _owner.Own(_context.MkIntConst(name));
        var minimum = Minimum(type);
        var maximum = minimum + (BigInteger.One << type.Width) - 1;
        _bounds.Add(_owner.Own(_context.MkLe(Number(minimum), value)));
        _bounds.Add(_owner.Own(_context.MkLe(value, Number(maximum))));
        _variables.Add(variable.Variable, value);
        return value;
    }

    private Expr? Binary(IrBinaryTerm binary)
    {
        binary = ArgumentNullGuard.NotNull(binary, nameof(binary));
        if (Encode(binary.Left) is not { } left || Encode(binary.Right) is not { } right)
        { return null; }
        if (binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual)
        {
            var same = _owner.Own(_context.MkEq(left, right));
            return binary.Operator == IrBinaryOperator.Equal ? same : _owner.Own(_context.MkNot(same));
        }
        return (left, right, binary.Operator) switch
        {
            (BoolExpr a, BoolExpr b, IrBinaryOperator.AndAlso) => _owner.Own(_context.MkAnd(a, b)),
            (BoolExpr a, BoolExpr b, IrBinaryOperator.OrElse) => _owner.Own(_context.MkOr(a, b)),
            (IntExpr x, IntExpr y, IrBinaryOperator.LessThan) => _owner.Own(_context.MkLt(x, y)),
            (IntExpr x, IntExpr y, IrBinaryOperator.LessThanOrEqual) => _owner.Own(_context.MkLe(x, y)),
            (IntExpr x, IntExpr y, IrBinaryOperator.GreaterThan) => _owner.Own(_context.MkLt(y, x)),
            (IntExpr x, IntExpr y, IrBinaryOperator.GreaterThanOrEqual) => _owner.Own(_context.MkLe(y, x)),
            (IntExpr x, IntExpr y, IrBinaryOperator.Add) => Wrap(_owner.Own(_context.MkAdd(x, y)), binary.Type),
            (IntExpr x, IntExpr y, IrBinaryOperator.Subtract) => Wrap(_owner.Own(_context.MkSub(x, y)), binary.Type),
            (IntExpr x, IntExpr y, IrBinaryOperator.Multiply) when binary.Left is IrIntegerTerm || binary.Right is IrIntegerTerm =>
                Wrap(_owner.Own(_context.MkMul(x, y)), binary.Type),
            _ => null
        };
    }

    private IntExpr Wrap(ArithExpr value, IrTypeId type)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = _factory.GetTypeInfo(type);
        // mod by a positive constant is Presburger arithmetic. Subtracting
        // the lower endpoint first handles signed overflow and narrowing.
        var minimum = Number(Minimum(info));
        var offset = _owner.Own(_context.MkSub(value, minimum));
        var reduced = _owner.Own(_context.MkMod((IntExpr)offset, Number(BigInteger.One << info.Width)));
        return (IntExpr)_owner.Own(_context.MkAdd(reduced, minimum));
    }

    private static BigInteger Minimum(IrTypeInfo type)
    {
        type = ArgumentNullGuard.NotNull(type, nameof(type));
        return type.Signed ? -(BigInteger.One << (type.Width - 1)) : BigInteger.Zero;
    }

    private IntNum Number(BigInteger value)
    {
        return _owner.Own(_context.MkInt(value.ToString(CultureInfo.InvariantCulture)));
    }

    internal BoolExpr? SmallWitness(VerificationQuery query, BackendCheckResult original)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        original = ArgumentNullGuard.NotNull(original, nameof(original));
        if (original.Model is not { } model ||
            !model.Assignments.Values.Any(static value => value.Kind == IrValueKind.Integer &&
                BigInteger.Abs(value.IntegerNumericValue) > 64))
        { return null; }
        var bounds = new List<BoolExpr>();
        foreach (var id in query.ModelVariables)
        {
            _meter.Consume();
            if (_variables.TryGetValue(id, out var variable) && variable is IntExpr integer)
            {
                bounds.Add(_owner.Own(_context.MkLe(Number(-64), integer)));
                bounds.Add(_owner.Own(_context.MkLe(integer, Number(64))));
            }
        }
        return bounds.Count == 0 ? null : _owner.Own(_context.MkAnd(bounds.ToArray()));
    }

    internal BackendCheckResult Decode(VerificationQuery query, Model model)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        var result = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        foreach (var id in query.ModelVariables)
        {
            _meter.Consume();
            var type = _factory.GetTypeInfo(_factory.GetVariableInfo(id).Type);
            if (!_variables.TryGetValue(id, out var variable))
            {
                result.Add(id, type.CreateDefaultValue(_factory));
                continue;
            }
            using var value = model.Evaluate(variable, true);
            // Z3's IntNum.BigInteger parses the native numeral using the
            // current culture, whose negative sign need not be ASCII '-'.
            if (value is IntNum number && type.Kind == IrTypeKind.Integer &&
                BigInteger.TryParse(number.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var decoded) &&
                decoded >= Minimum(type) && decoded < Minimum(type) + (BigInteger.One << type.Width))
            {
                result.Add(id, type.Signed ? _factory.CreateIntegerValue(type.Id, (long)decoded) :
                    _factory.CreateIntegerValue(type.Id, (ulong)decoded));
            }
            else if (type.Kind == IrTypeKind.Boolean && (value.IsTrue || value.IsFalse))
            { result.Add(id, _factory.CreateBooleanValue(value.IsTrue)); }
            else
            { return BackendCheckResult.Unknown(BackendFailureReason.MalformedResult); }
        }
        return BackendCheckResult.Satisfiable(new BackendModel(result.ToImmutable()));
    }
}
