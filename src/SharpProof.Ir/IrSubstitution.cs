namespace SharpProof.Ir;

internal static class IrSubstitution
{
    public static IrTerm Substitute(
        IrFactory factory,
        IrTerm root,
        IrVarId variable,
        IrTerm replacement)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(replacement, nameof(replacement));
        factory.EnsureTerm(root, nameof(root));

        var replacementMap = CreateReplacementMap(
            factory,
            new Dictionary<IrVarId, IrTerm>(1) { [variable] = replacement });
        return SubstituteValidated(factory, root, replacementMap);
    }

    public static IrTerm Substitute(
        IrFactory factory,
        IrTerm root,
        IReadOnlyDictionary<IrVarId, IrTerm> replacements)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(replacements, nameof(replacements));

        factory.EnsureTerm(root, nameof(root));
        var replacementMap = CreateReplacementMap(factory, replacements);
        return SubstituteValidated(factory, root, replacementMap);
    }

    private static IrTerm SubstituteValidated(
        IrFactory factory,
        IrTerm root,
        Dictionary<IrVarId, IrTerm> replacementMap)
    {
        if (replacementMap.Count == 0)
        {
            return root;
        }

        return Rewrite(
            factory,
            root,
            replacementMap,
            new Dictionary<IrId, IrTerm>(),
            allowedVariables: null,
            out _);
    }

    // Substitutes variables and rebuilds each element or field read,
    // bottom-up, from the original read and its rewritten operands; a null
    // result rebuilds it as usual.
    internal static IrTerm SubstituteWithReads(
        IrFactory factory,
        IrTerm root,
        IReadOnlyDictionary<IrVarId, IrTerm> replacements,
        Func<IrTerm, Func<IrTerm, IrTerm>, IrTerm?> read)
    {
        replacements = RepositoryParameterGuard.NotNull(replacements, nameof(replacements));
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(read, nameof(read));
        factory.EnsureTerm(root, nameof(root));
        var replacementMap = CreateReplacementMap(factory, replacements);
        return Rewrite(factory, root, replacementMap, new Dictionary<IrId, IrTerm>(), allowedVariables: null, out _, read);
    }

    internal static bool TrySubstitute(
        IrFactory factory,
        IrTerm root,
        IReadOnlyDictionary<IrVarId, IrTerm> replacements,
        ImmutableHashSet<IrVarId>? freeVariables,
        out IrTerm result)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(root, nameof(root));
        ArgumentNullGuard.NotNull(replacements, nameof(replacements));

        factory.EnsureTerm(root, nameof(root));
        var replacementMap = CreateReplacementMap(factory, replacements);
        result = Rewrite(
            factory,
            root,
            replacementMap,
            new Dictionary<IrId, IrTerm>(),
            freeVariables?.WithComparer(EqualityComparer<IrVarId>.Default),
            out var variablesValid);
        return variablesValid;
    }

    public static ImmutableArray<IrTerm> SubstituteMany(
        IrFactory factory,
        IReadOnlyList<IrTerm> roots,
        IReadOnlyDictionary<IrVarId, IrTerm> replacements)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        ArgumentNullGuard.NotNull(roots, nameof(roots));
        ArgumentNullGuard.NotNull(replacements, nameof(replacements));

        // IReadOnlyList is a caller-owned view, not an immutable snapshot.
        // Validate and process the same materialized roots so a changing view
        // cannot substitute terms that were never checked for factory ownership.
        var rootSnapshot = roots.ToImmutableArray();
        foreach (var root in rootSnapshot)
        {
            ArgumentNullGuard.NotNull(root, nameof(roots));
            factory.EnsureTerm(root, nameof(roots));
        }

        var replacementMap = CreateReplacementMap(factory, replacements);
        if (replacementMap.Count == 0)
        {
            return [.. rootSnapshot];
        }

        var memo = new Dictionary<IrId, IrTerm>();
        var result = ImmutableArray.CreateBuilder<IrTerm>(rootSnapshot.Length);
        foreach (var root in rootSnapshot)
        {
            result.Add(Rewrite(
                factory,
                root,
                replacementMap,
                memo,
                allowedVariables: null,
                out _));
        }

        return result.MoveToImmutable();
    }

    // One term with variables replaced, for a caller that rebuilds many in the
    // order they were made. memo keeps what each became.
    internal static IrTerm Replace(IrFactory factory, IrTerm term, Dictionary<IrVarId, IrTerm> replacements,
        Dictionary<IrId, IrTerm> memo)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        term = RepositoryParameterGuard.NotNull(term, nameof(term));
        replacements = RepositoryParameterGuard.NotNull(replacements, nameof(replacements));
        memo = RepositoryParameterGuard.NotNull(memo, nameof(memo));
        return Rewrite(factory, term, replacements, memo, allowedVariables: null, out _);
    }

    private static Dictionary<IrVarId, IrTerm> CreateReplacementMap(
        IrFactory factory,
        IReadOnlyDictionary<IrVarId, IrTerm> replacements)
    {
        // Materialize the caller-supplied view once. IReadOnlyDictionary is an
        // interface, not an immutable snapshot; validation and rewriting must
        // operate on the same mapping.
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        var replacementMap = new Dictionary<IrVarId, IrTerm>(replacements.Count);
        var replacementOrder = new List<KeyValuePair<IrVarId, IrTerm>>(replacements.Count);
        foreach (var replacement in replacements)
        {
            if (replacementMap.ContainsKey(replacement.Key))
            {
                throw new ArgumentException("An item with the same key has already been added. Key: " + replacement.Key);
            }
            replacementMap.Add(replacement.Key, replacement.Value);
            replacementOrder.Add(replacement);
        }
        foreach (var replacement in replacementOrder)
        {
            var variable = factory.GetVariableInfo(replacement.Key);
            ArgumentNullGuard.NotNull(replacement.Value, nameof(replacements));
            factory.EnsureTerm(replacement.Value, nameof(replacements));
            if (variable.Type != replacement.Value.Type)
            {
                throw new ArgumentException(
                    "A replacement term must have the same type as its variable.",
                    nameof(replacements));
            }
        }

        return replacementMap;
    }

    /// <summary>
    /// Rewrites the term bottom-up using an explicit stack. Terms are a
    /// hash-consed DAG whose depth is bounded only by the source expression, and
    /// StackOverflowException is uncatchable, so this must not recurse.
    /// </summary>
    private static IrTerm Rewrite(
        IrFactory factory,
        IrTerm root,
        Dictionary<IrVarId, IrTerm> replacements,
        Dictionary<IrId, IrTerm> memo,
        ImmutableHashSet<IrVarId>? allowedVariables,
        out bool variablesValid,
        Func<IrTerm, Func<IrTerm, IrTerm>, IrTerm?>? read = null)
    {
        variablesValid = true;
        if (memo.TryGetValue(root.Id, out var cachedRoot))
        {
            return cachedRoot;
        }
        if (root is IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrNullTerm or IrEmptyArrayTerm)
        {
            memo[root.Id] = root;
            return root;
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
            if (!ready)
            {
                if (term is IrVariableTerm variable)
                {
                    if (replacements.TryGetValue(variable.Variable, out var replacement))
                    {
                        memo[term.Id] = replacement;
                        continue;
                    }
                    if (allowedVariables == null || !allowedVariables.Contains(variable.Variable))
                    {
                        variablesValid = false;
                    }
                }
                children.Clear();
                IrTraversal.PushChildren(term, children);
                if (children.Count != 0)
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
            }
            var rewritten = (read != null && term is IrSequenceAccessTerm or IrOpaqueTerm
                ? read(term, child => memo[child.Id])
                : null) ?? RewriteNode(factory, term, memo);
            memo[term.Id] = rewritten;
        }
        return memo[root.Id];
    }

    private static IrTerm RewriteNode(
        IrFactory factory,
        IrTerm term,
        Dictionary<IrId, IrTerm> memo)
    {
        return term.Accept(RewriteVisitor.Instance, (factory, memo));
    }

    private sealed class RewriteVisitor : IIrTermVisitor<(IrFactory Factory, Dictionary<IrId, IrTerm> Memo), IrTerm>
    {
        internal static RewriteVisitor Instance { get; } = new();

        public IrTerm Visit(IrBooleanTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrIntegerTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrStringTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrNullTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrEmptyArrayTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrVariableTerm term, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            return term;
        }

        public IrTerm Visit(IrOpaqueTerm opaque, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            var receiver = IrSubstitution.VisitNullable(state.Memo, opaque.Receiver);
            ImmutableArray<IrTerm>.Builder? argumentBuilder = null;
            for (var index = 0; index < opaque.Arguments.Length; index++)
            {
                var argument = IrSubstitution.Visit(state.Memo, opaque.Arguments[index]);
                if (ReferenceEquals(argument, opaque.Arguments[index]))
                {
                    continue;
                }

                argumentBuilder ??= opaque.Arguments.ToBuilder();
                argumentBuilder[index] = argument;
            }

            if (ReferenceEquals(receiver, opaque.Receiver) &&
                argumentBuilder is null)
            {
                return opaque;
            }

            var arguments = argumentBuilder?.ToImmutable() ?? opaque.Arguments;
            return state.Factory.RebuildOpaque(
                opaque.Member, receiver, arguments, opaque.Purity, opaque.Operation);
        }

        public IrTerm Visit(IrUnaryTerm unary, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            unary = RepositoryParameterGuard.NotNull(unary, nameof(unary));
            var operand = IrSubstitution.Visit(state.Memo, unary.Operand);
            return ReferenceEquals(operand, unary.Operand)
                ? unary
                : state.Factory.Unary(unary.Operator, operand);
        }

        public IrTerm Visit(IrBinaryTerm binary, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
            var left = IrSubstitution.Visit(state.Memo, binary.Left);
            var right = IrSubstitution.Visit(state.Memo, binary.Right);
            return ReferenceEquals(left, binary.Left) &&
                   ReferenceEquals(right, binary.Right)
                ? binary
                : binary.Allocation != 0 ? state.Factory.StringConcatEvaluation(left, right, binary.Allocation)
                : state.Factory.RewriteBinary(binary.Operator, left, right);
        }

        public IrTerm Visit(IrConditionalTerm conditional, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            conditional = RepositoryParameterGuard.NotNull(conditional, nameof(conditional));
            var condition = IrSubstitution.Visit(state.Memo, conditional.Condition);
            var whenTrue = IrSubstitution.Visit(state.Memo, conditional.WhenTrue);
            var whenFalse = IrSubstitution.Visit(state.Memo, conditional.WhenFalse);
            return ReferenceEquals(condition, conditional.Condition) &&
                   ReferenceEquals(whenTrue, conditional.WhenTrue) &&
                   ReferenceEquals(whenFalse, conditional.WhenFalse)
                ? conditional
                : state.Factory.Conditional(condition, whenTrue, whenFalse);
        }

        public IrTerm Visit(IrCastTerm cast, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            cast = RepositoryParameterGuard.NotNull(cast, nameof(cast));
            var operand = IrSubstitution.Visit(state.Memo, cast.Operand);
            return ReferenceEquals(operand, cast.Operand)
                ? cast
                : state.Factory.Cast(cast.Type, operand);
        }

        public IrTerm Visit(IrTypeTestTerm test, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            test = RepositoryParameterGuard.NotNull(test, nameof(test));
            var value = IrSubstitution.Visit(state.Memo, test.Value);
            return ReferenceEquals(value, test.Value)
                ? test
                : state.Factory.TypeTest(value, test.Tested, test.Exact);
        }

        public IrTerm Visit(IrLengthTerm length, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            length = RepositoryParameterGuard.NotNull(length, nameof(length));
            var value = IrSubstitution.Visit(state.Memo, length.Value);
            return ReferenceEquals(value, length.Value)
                ? length
                : state.Factory.Length(value);
        }

        public IrTerm Visit(IrSequenceAccessTerm access, (IrFactory Factory, Dictionary<IrId, IrTerm> Memo) state)
        {
            access = RepositoryParameterGuard.NotNull(access, nameof(access));
            var sequence = IrSubstitution.Visit(state.Memo, access.Sequence);
            var index = IrSubstitution.Visit(state.Memo, access.Index);
            return ReferenceEquals(sequence, access.Sequence) &&
                   ReferenceEquals(index, access.Index)
                ? access
                : state.Factory.SequenceAccess(sequence, index);
        }
    }

    private static IrTerm Visit(Dictionary<IrId, IrTerm> memo, IrTerm child)
    {
        return memo[child.Id];
    }

    private static IrTerm? VisitNullable(Dictionary<IrId, IrTerm> memo, IrTerm? child)
    {
        return child == null ? null : Visit(memo, child);
    }
}
