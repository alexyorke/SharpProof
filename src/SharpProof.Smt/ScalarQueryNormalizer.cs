namespace SharpProof.Smt;

// Only scalar terms have a complete, context-independent interpretation here.
// In particular, reference facts and opaque values can depend on the session.
internal sealed class ScalarQueryNormalizer
{
    private readonly Dictionary<IrVarId, List<string>> _occurrences = [];
    private readonly Dictionary<IrVarId, int> _names = [];
    private readonly IrFactory _factory;
    private int _remaining = 256;

    private ScalarQueryNormalizer(IrFactory factory)
    {
        _factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
    }

    internal static (string Key, int[] Order, int? EntailingIndex)? Normalize(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        if (query.Assumptions.Length > 64)
        { return null; }
        if (query.ModelVariables.Length == 1 && query.Assumptions.Length <= 4 &&
            FlatComparisons(query) is { } simple)
        { return simple; }
        foreach (var variable in query.ModelVariables)
        {
            meter.PollCancellation();
            var type = query.Factory.GetTypeInfo(query.Factory.GetVariableInfo(variable).Type);
            if (type.Kind is not (IrTypeKind.Boolean or IrTypeKind.Integer))
            { return null; }
        }
        var normalizer = new ScalarQueryNormalizer(query.Factory);
        var roots = new Node[query.Assumptions.Length + 1];
        for (var i = 0; i < roots.Length; i++)
        {
            var term = i == 0 ? query.Goal.Predicate : query.Assumptions[i - 1].Predicate;
            if (normalizer.Build(term, meter) is not { } node)
            { return null; }
            roots[i] = node;
            normalizer.Collect(node, (i == 0 ? "G" : "A") + node.Shape);
        }
        // Every occurrence includes its root shape and position. Equal contexts
        // can still be symmetric. A tie may miss a cache hit, but the final
        // serialization always retains the full variable sharing pattern.
        foreach (var entry in normalizer._occurrences)
        {
            entry.Value.Sort(StringComparer.Ordinal);
        }
        foreach (var variable in normalizer._occurrences.OrderBy(static pair => string.Join("|", pair.Value), StringComparer.Ordinal))
        {
            normalizer._names.Add(variable.Key, normalizer._names.Count);
        }
        var assertions = new string[query.Assumptions.Length];
        var order = new int[assertions.Length];
        for (var i = 0; i < order.Length; i++)
        {
            assertions[i] = normalizer.Render(roots[i + 1]);
            order[i] = i;
        }
        Array.Sort(assertions, order, StringComparer.Ordinal);
        meter.PollCancellation();
        return (normalizer.Render(roots[0]) + "|" + string.Join("|", assertions), order, null);
    }

    // A single symbol has no renaming ties. Encode each comparison in a fixed
    // width record, preserving every constant bit and the semantic type.
    private static (string Key, int[] Order, int? EntailingIndex)? FlatComparisons(VerificationQuery query)
    {
        query = ArgumentNullGuard.NotNull(query, nameof(query));
        const int width = 7;
        Span<char> buffer = stackalloc char[1 + 5 * width];
        buffer[0] = '#';
        var order = new int[query.Assumptions.Length];
        IrIntegerTerm? goalLiteral = null;
        var goalOperator = IrBinaryOperator.Equal;
        int? entailingIndex = null;
        for (var i = 0; i <= order.Length; i++)
        {
            var term = i == 0 ? query.Goal.Predicate : query.Assumptions[i - 1].Predicate;
            if (term is not IrBinaryTerm binary)
            { return null; }
            var op = binary.Operator;
            if (op is not (IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.LessThan or
                IrBinaryOperator.LessThanOrEqual or IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual))
            { return null; }
            var literal = binary.Right as IrIntegerTerm;
            if (literal is null && binary.Left is IrIntegerTerm reversed && binary.Right is IrVariableTerm)
            {
                literal = reversed;
                op = op switch
                {
                    IrBinaryOperator.LessThan => IrBinaryOperator.GreaterThan,
                    IrBinaryOperator.LessThanOrEqual => IrBinaryOperator.GreaterThanOrEqual,
                    IrBinaryOperator.GreaterThan => IrBinaryOperator.LessThan,
                    IrBinaryOperator.GreaterThanOrEqual => IrBinaryOperator.LessThanOrEqual,
                    _ => op
                };
            }
            else if (literal is null || binary.Left is not IrVariableTerm)
            { return null; }
            var record = buffer.Slice(1 + i * width, width);
            record[0] = (char)op;
            record[1] = (char)literal.Width;
            record[2] = literal.Signed ? 's' : 'u';
            record[3] = (char)(literal.Bits >> 48);
            record[4] = (char)(literal.Bits >> 32);
            record[5] = (char)(literal.Bits >> 16);
            record[6] = (char)literal.Bits;
            if (i == 0)
            {
                goalLiteral = literal;
                goalOperator = op;
                continue;
            }
            // All comparisons in this path refer to the same variable. A
            // singleton domain proves a goal exactly when that value satisfies
            // the goal, including signed comparisons and unsigned 64-bit values.
            if (op == IrBinaryOperator.Equal && goalLiteral != null &&
                literal.Type == goalLiteral.Type &&
                IrBitVectorOperations.Evaluate(goalOperator, literal.Integer, goalLiteral.Integer).Bits == 1)
            { entailingIndex ??= i - 1; }
            var position = i - 1;
            while (position > 0)
            {
                var previous = buffer.Slice(1 + position * width, width);
                if (previous.SequenceCompareTo(record) <= 0)
                { break; }
                for (var j = 0; j < width; j++)
                { (previous[j], record[j]) = (record[j], previous[j]); }
                order[position] = order[position - 1];
                position--;
                record = previous;
            }
            order[position] = i - 1;
        }
        return (buffer.Slice(0, 1 + (order.Length + 1) * width).ToString(), order, entailingIndex);
    }

    private Node? Build(IrTerm term, SmtQueryResourceMeter meter)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        meter.PollCancellation();
        // Bound the expanded tree even for a heavily shared IR DAG.
        if (--_remaining < 0)
        { return null; }
        var info = _factory.GetTypeInfo(term.Type);
        if (info.Kind is not (IrTypeKind.Integer or IrTypeKind.Boolean))
        { return null; }
        var type = info.Kind == IrTypeKind.Boolean ? "b" :
            (info.Signed ? "s" : "u") + info.Width.ToString(CultureInfo.InvariantCulture);
        switch (term)
        {
            case IrBooleanTerm boolean:
                return new(boolean.Value ? "T" : "F");
            case IrIntegerTerm integer:
                return new("I" + type + ":" + integer.Bits.ToString(CultureInfo.InvariantCulture));
            case IrVariableTerm variable:
                return new("V" + type, Variable: variable.Variable);
            case IrCastTerm cast:
                return Unary("C" + type, cast.Operand, meter);
            case IrUnaryTerm unary:
                return Unary("U" + (int)unary.Operator, unary.Operand, meter);
            case IrBinaryTerm binary when binary.Operator is not (IrBinaryOperator.StringConcat or IrBinaryOperator.StringEquals):
                var left = Build(binary.Left, meter);
                var right = Build(binary.Right, meter);
                if (left is null || right is null)
                { return null; }
                var op = binary.Operator;
                if (op is IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual)
                {
                    (left, right) = (right, left);
                    op = op == IrBinaryOperator.GreaterThan ? IrBinaryOperator.LessThan : IrBinaryOperator.LessThanOrEqual;
                }
                var commutative = op is IrBinaryOperator.Add or IrBinaryOperator.Multiply or IrBinaryOperator.Equal or
                    IrBinaryOperator.NotEqual or IrBinaryOperator.BitwiseAnd or IrBinaryOperator.BitwiseOr or IrBinaryOperator.BitwiseXor;
                if (commutative && string.CompareOrdinal(left.Shape, right.Shape) > 0)
                { (left, right) = (right, left); }
                return new("B" + (int)op, left, right, Commutative: commutative);
            default:
                return null;
        }
    }

    private Node? Unary(string token, IrTerm operand, SmtQueryResourceMeter meter)
    {
        token = ArgumentNullGuard.NotNull(token, nameof(token));
        operand = ArgumentNullGuard.NotNull(operand, nameof(operand));
        meter = ArgumentNullGuard.NotNull(meter, nameof(meter));
        return Build(operand, meter) is { } child ? new(token, child) : null;
    }

    private void Collect(Node node, string path)
    {
        node = ArgumentNullGuard.NotNull(node, nameof(node));
        path = ArgumentNullGuard.NotNull(path, nameof(path));
        if (node.Variable is { } variable)
        {
            if (!_occurrences.TryGetValue(variable, out var paths))
            { _occurrences.Add(variable, paths = []); }
            paths.Add(path);
        }
        if (node.Left is { } left)
        { Collect(left, path + "L"); }
        if (node.Right is { } right)
        { Collect(right, path + (node.Commutative && node.Left!.Shape == right.Shape ? "L" : "R")); }
    }

    private string Render(Node node)
    {
        node = ArgumentNullGuard.NotNull(node, nameof(node));
        if (node.Variable is { } variable)
        { return node.Token + ":" + _names[variable].ToString(CultureInfo.InvariantCulture); }
        if (node.Left is not { } left)
        { return node.Token; }
        var first = Render(left);
        if (node.Right is not { } right)
        { return node.Token + "(" + first + ")"; }
        var second = Render(right);
        if (node.Commutative && string.CompareOrdinal(first, second) > 0)
        { (first, second) = (second, first); }
        return node.Token + "(" + first + "," + second + ")";
    }

    private sealed record Node(string Token, Node? Left = null, Node? Right = null, IrVarId? Variable = null, bool Commutative = false)
    {
        public string Token { get; init; } = Token ?? throw new ArgumentNullException(nameof(Token));
        internal string Shape { get; } = Left is null ? Token : Token + "(" + Left.Shape + "," + Right?.Shape + ")";
    }
}
