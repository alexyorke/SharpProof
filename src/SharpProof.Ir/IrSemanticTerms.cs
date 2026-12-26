namespace SharpProof.Ir;

/// <summary>
/// Canonical Boolean constructions used by callable verification.
/// Each input belongs to the same factory and has Boolean type.
/// </summary>
internal static class IrSemanticTerms
{
    public static IrTerm Guard(
        IrFactory factory,
        IrTerm condition,
        IrTerm consequence)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(condition, nameof(condition));
        ArgumentNullGuard.NotNull(consequence, nameof(consequence));
        return factory.Binary(
            IrBinaryOperator.OrElse,
            factory.Unary(IrUnaryOperator.Not, condition),
            consequence);
    }

    public static IrTerm Conjoin(
        IrFactory factory,
        ImmutableArray<IrTerm> terms)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        if (terms.IsDefault)
        { throw new ArgumentNullException(nameof(terms)); }
        return Combine(factory, terms, IrBinaryOperator.AndAlso, identity: true);
    }

    public static IrTerm Disjoin(
        IrFactory factory,
        ImmutableArray<IrTerm> terms)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        if (terms.IsDefault)
        { throw new ArgumentNullException(nameof(terms)); }
        return Combine(factory, terms, IrBinaryOperator.OrElse, identity: false);
    }

    private static IrTerm Combine(
        IrFactory factory,
        ImmutableArray<IrTerm> terms,
        IrBinaryOperator @operator,
        bool identity)
    {
        if (terms.Length == 0)
        {
            return factory.Boolean(identity);
        }

        return Visit(0, terms.Length);

        IrTerm Visit(int start, int count)
        {
            if (count == 1)
            {
                return IrFactory.RequireBooleanTerm(
                    factory,
                    terms[start],
                    nameof(terms),
                    "The term must be boolean.");
            }

            var leftCount = count / 2;
            return factory.Binary(
                @operator,
                Visit(start, leftCount),
                Visit(start + leftCount, count - leftCount));
        }
    }

}

internal static class IrTermAnalysis
{
    public static ImmutableHashSet<IrVarId> CollectVariables(IrTerm root)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        return IrTraversal.CollectVariables(root);
    }

    /// <summary>
    /// Measures term depth without recursion so checking an over-deep term
    /// cannot itself overflow the process stack.
    /// </summary>
    public static int GetDepth(IrTerm root)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        return GetDepth(root, []);
    }

    internal static int GetDepth(IrTerm root, Dictionary<IrId, int> memo)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(memo, nameof(memo));
        if (memo.TryGetValue(root.Id, out var existing))
        {
            return existing;
        }
        if (root is IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrNullTerm or IrEmptyArrayTerm or IrVariableTerm)
        {
            memo[root.Id] = 1;
            return 1;
        }
        var pending = new Stack<(IrTerm Term, bool Ready)>();
        var children = new Stack<IrTerm>();
        pending.Push((root, false));
        while (pending.Count != 0)
        {
            var (term, ready) = pending.Pop();
            if (memo.ContainsKey(term.Id))
            {
                continue;
            }
            children.Clear();
            IrTraversal.PushChildren(term, children);
            if (!ready && children.Count != 0)
            {
                pending.Push((term, true));
                while (children.Count != 0)
                {
                    var child = children.Pop();
                    if (!memo.ContainsKey(child.Id))
                    {
                        pending.Push((child, false));
                    }
                }
                continue;
            }
            var depth = 1;
            while (children.Count != 0)
            {
                depth = Math.Max(depth, 1 + memo[children.Pop().Id]);
            }
            memo[term.Id] = depth;
        }
        return memo[root.Id];
    }
}
