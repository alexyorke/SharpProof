namespace SharpProof.Ir;

internal static class IrTraversal
{
    internal static ImmutableArray<IrTerm> GetChildren(IrTerm term)
    {
        ArgumentNullGuard.NotNull(term, nameof(term));
        return term switch
        {
            IrOpaqueTerm opaque =>
                opaque.Receiver == null
                    ? opaque.Arguments
                    : opaque.Arguments.Insert(0, opaque.Receiver),
            IrUnaryTerm unary => [unary.Operand],
            IrBinaryTerm binary => [binary.Left, binary.Right],
            IrConditionalTerm conditional =>
                [conditional.Condition, conditional.WhenTrue, conditional.WhenFalse],
            IrCastTerm cast => [cast.Operand],
            IrLengthTerm length => [length.Value],
            IrTypeTestTerm test => [test.Value],
            IrSequenceAccessTerm access => [access.Sequence, access.Index],
            _ => []
        };
    }

    internal static ImmutableStack<IrTerm> PushChildren(
        IrTerm term,
        ImmutableStack<IrTerm> pending)
    {
        ArgumentNullGuard.NotNull(term, nameof(term));
        ArgumentNullGuard.NotNull(pending, nameof(pending));
        foreach (var child in GetChildren(term))
        {
            pending = pending.Push(child);
        }
        return pending;
    }

    internal static void PushChildren(IrTerm term, Stack<IrTerm> pending)
    {
        ArgumentNullGuard.NotNull(term, nameof(term));
        ArgumentNullGuard.NotNull(pending, nameof(pending));
        switch (term)
        {
            case IrOpaqueTerm opaque:
                if (opaque.Receiver != null)
                {
                    pending.Push(opaque.Receiver);
                }
                foreach (var argument in opaque.Arguments)
                {
                    pending.Push(argument);
                }
                break;
            case IrUnaryTerm unary:
                pending.Push(unary.Operand);
                break;
            case IrBinaryTerm binary:
                pending.Push(binary.Left);
                pending.Push(binary.Right);
                break;
            case IrConditionalTerm conditional:
                pending.Push(conditional.Condition);
                pending.Push(conditional.WhenTrue);
                pending.Push(conditional.WhenFalse);
                break;
            case IrCastTerm cast:
                pending.Push(cast.Operand);
                break;
            case IrLengthTerm length:
                pending.Push(length.Value);
                break;
            case IrTypeTestTerm test:
                pending.Push(test.Value);
                break;
            case IrSequenceAccessTerm access:
                pending.Push(access.Sequence);
                pending.Push(access.Index);
                break;
        }
    }

    internal static bool Any(IrTerm root, Func<IrTerm, bool> predicate)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(predicate, nameof(predicate));
        var pending = new Stack<IrTerm>();
        var visited = new HashSet<IrId>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            var term = pending.Pop();
            if (!visited.Add(term.Id))
            {
                continue;
            }
            if (predicate(term))
            {
                return true;
            }
            PushChildren(term, pending);
        }
        return false;
    }

    internal static ImmutableHashSet<IrVarId> CollectVariables(IrTerm root)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        var variables = new HashSet<IrVarId>();
        CollectVariablesInto(root, variables, [], []);
        return variables.Count == 0 ? ImmutableHashSet<IrVarId>.Empty : variables.ToImmutableHashSet();
    }

    internal static ImmutableHashSet<IrVarId> CollectVariables(IEnumerable<IrTerm> roots)
    {
        roots = RepositoryParameterGuard.NotNull(roots, nameof(roots));
        var variables = new HashSet<IrVarId>();
        var visited = new HashSet<IrId>();
        var pending = new Stack<IrTerm>();
        foreach (var root in roots)
        {
            CollectVariablesInto(root, variables, visited, pending);
        }
        return variables.Count == 0 ? ImmutableHashSet<IrVarId>.Empty : variables.ToImmutableHashSet();
    }

    internal static void CollectVariablesInto(IrTerm root, HashSet<IrVarId> variables, HashSet<IrId> visited, Stack<IrTerm> pending)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(variables, nameof(variables));
        ArgumentNullGuard.NotNull(visited, nameof(visited));
        ArgumentNullGuard.NotNull(pending, nameof(pending));
        if (root is IrVariableTerm leaf)
        {
            variables.Add(leaf.Variable);
            return;
        }
        if (root is IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrNullTerm or IrEmptyArrayTerm)
        {
            return;
        }
        pending.Push(root);
        while (pending.Count != 0)
        {
            var term = pending.Pop();
            if (!visited.Add(term.Id))
            {
                continue;
            }
            if (term is IrVariableTerm variable)
            {
                variables.Add(variable.Variable);
                continue;
            }
            PushChildren(term, pending);
        }
    }

    internal static (T Value, ImmutableDictionary<IrId, T> Memo) FoldBottomUp<T>(
        IrTerm root,
        ImmutableDictionary<IrId, T> memo,
        Func<IrTerm, ImmutableArray<IrTerm>, ImmutableDictionary<IrId, T>, T> combine)
    {
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(memo, nameof(memo));
        ArgumentNullGuard.NotNull(combine, nameof(combine));
        var memoBuilder = memo.ToBuilder();
        var pending = new Stack<(IrTerm Term, bool ChildrenReady, ImmutableArray<IrTerm> Children)>();
        pending.Push((root, false, []));
        while (pending.Count != 0)
        {
            var (term, childrenReady, children) = pending.Pop();
            if (memoBuilder.ContainsKey(term.Id))
            {
                continue;
            }

            if (!childrenReady)
            {
                children = GetChildren(term);
                if (children.Length != 0)
                {
                    pending.Push((term, true, children));
                    foreach (var child in children)
                    {
                        if (!memoBuilder.ContainsKey(child.Id))
                        {
                            pending.Push((child, false, []));
                        }
                    }

                    continue;
                }
            }

            memoBuilder.Add(term.Id, combine(term, children, memoBuilder.ToImmutable()));
        }

        return (memoBuilder[root.Id], memoBuilder.ToImmutable());
    }
}
