namespace SharpProof.Smt;

internal static class HornInvariantSearch
{
    // Z3 5.4.2 and 5.5.0 can recurse without end in Spacer's e-graph projection and
    // overflow the stack: https://github.com/Z3Prover/z3/issues/12237.
    // Z3 reads this setting only globally; the classic projection is unaffected.
    static HornInvariantSearch() => Global.SetParameter("smt.qsat_use_qel", "false");

    public static ImmutableDictionary<IrMemberId, IrTerm> Propose(IrFactory factory, ImmutableArray<VerificationQuery> clauses,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> states, uint rlimit, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfMissing(clauses.IsDefault, nameof(clauses));
        ArgumentNullGuard.NotNull(states, nameof(states));
        using var context = new Context();
        using var owner = new Z3ExpressionOwner();
        var encoder = new BvEncoder(context, factory, owner, enableInvariantRelations: true);
        try
        {
            context.UpdateParamValue("rlimit", rlimit.ToString(CultureInfo.InvariantCulture));
            using var interrupt = cancellationToken.Register(context.Interrupt);
            return new Search(context, factory, owner, encoder, states, rlimit, cancellationToken).Run(clauses);
        }
        catch (Exception exception) when (exception is UnsupportedIrEncodingException or SmtResourceLimitException or Z3Exception)
        { return ImmutableDictionary<IrMemberId, IrTerm>.Empty; }
        finally
        { encoder.DisposeReferences(); }
    }

    private sealed class Search(Context context, IrFactory factory, Z3ExpressionOwner owner, BvEncoder encoder,
        ImmutableDictionary<IrMemberId, ImmutableArray<IrTerm>> states, uint rlimit, CancellationToken cancellationToken)
    {
        private readonly SmtQueryResourceMeter _meter = (states is null ? throw new System.ArgumentNullException(nameof(states)) : (encoder is null ? throw new System.ArgumentNullException(nameof(encoder)) : (owner is null ? throw new System.ArgumentNullException(nameof(owner)) : (factory is null ? throw new System.ArgumentNullException(nameof(factory)) : (context is null ? throw new System.ArgumentNullException(nameof(context)) : new(rlimit, cancellationToken))))));
        private readonly Dictionary<string, IrTerm> _names = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FuncDecl> _relations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Expr> _integers = new(StringComparer.Ordinal);
        private int _unknownCount;
        private readonly Dictionary<uint, Expr> _converted = [];
        private readonly Dictionary<string, Expr> _applications = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Function, ImmutableArray<Expr> Arguments, uint Width)> _applied = new(StringComparer.Ordinal);
        private readonly List<FuncDecl> _relationOrder = [];
        private FuncDecl? _error;

        internal ImmutableDictionary<IrMemberId, IrTerm> Run(ImmutableArray<VerificationQuery> clauses)
        {
            RepositoryParameterGuard.ThrowIfMissing(clauses.IsDefault, nameof(clauses));
            var proposals = ImmutableDictionary.CreateBuilder<IrMemberId, IrTerm>();
            _error = context.MkFuncDecl("error", [], context.BoolSort);
            var rules = ImmutableArray.CreateBuilder<BoolExpr>();
            foreach (var clause in clauses)
            {
                var body = clause.Assumptions.Select(assumption => Atom(encoder.EncodeBoolean(assumption.Predicate, _meter))).ToImmutableList();
                foreach (var (guards, head) in Heads(encoder.EncodeBoolean(clause.Goal.Predicate, _meter)))
                { rules.Add((BoolExpr)Integer(Own(context.MkImplies(Own(context.MkAnd([.. body, .. guards])), head)))); }
            }
            if (encoder.ReferenceFacts.Count != 0 || encoder.Relations!.Count == 0)
            { return proposals.ToImmutable(); }
            using var fixedpoint = context.MkFixedpoint();
            using var parameters = context.MkParams();
            parameters.Add("engine", "spacer");
            using var interruptParameter = context.MkSymbol("ctrl_c");
            parameters.Add(interruptParameter, false);
            fixedpoint.Parameters = parameters;
            foreach (var relation in _relationOrder)
            { fixedpoint.RegisterRelation(relation); }
            fixedpoint.RegisterRelation(_error);
            foreach (var converted in rules.ToImmutable())
            {
                var rule = Ackermann(converted);
                var (constants, constantOrder) = CollectIntegerConstants(rule);
                fixedpoint.AddRule(constants.Count == 0 ? rule : Own(context.MkForall([.. constantOrder.Select(name => constants[name])], rule)));
            }
            if (fixedpoint.Query(Own((BoolExpr)context.MkApp(_error))) != Status.UNSATISFIABLE)
            { return proposals.ToImmutable(); }
            foreach (var relation in encoder.RelationDeclarations)
            {
                if (!_relations.TryGetValue(relation.Value.Name.ToString(), out var integer))
                { continue; }
                var state = states.TryGetValue(relation.Key, out var known)
                    ? known : throw new ArgumentException("Every invariant relation requires a state.");
                var domain = integer.Domain.ToImmutableArray();
                if (state.Length != domain.Length)
                { throw new ArgumentException("An invariant state must match its relation's arity."); }
                var arguments = state.Select((term, ordinal) =>
                    ((ordinal < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(ordinal)) : (term is null ? throw new System.ArgumentNullException(nameof(term)) : (Own(context.MkConst("state" + ordinal.ToString(CultureInfo.InvariantCulture), domain[ordinal])))))).ToImmutableArray();
                for (var ordinal = 0; ordinal < state.Length; ordinal++)
                { _names[arguments[ordinal].FuncDecl.Name.ToString()] = state[ordinal]; }
                var cover = Own(fixedpoint.GetCoverDelta(-1, integer));
                if (Translate(Own(cover.SubstituteVars(arguments.ToArray()))) is { } invariant && invariant.Type == factory.BooleanType)
                { proposals[relation.Key] = invariant; }
            }
            return proposals.ToImmutable();
        }

        private BoolExpr Ackermann(BoolExpr rule)
        {
            var (constants, _) = CollectIntegerConstants(rule);
            var applied = constants.Keys.Where(_applied.ContainsKey).OrderBy(name => name, StringComparer.Ordinal).ToImmutableArray();
            var congruence = ImmutableArray.CreateBuilder<BoolExpr>();
            foreach (var name in applied)
            {
                if (_applied[name].Width is var width and > 0)
                {
                    var bound = System.Numerics.BigInteger.One << (int)(width - 1);
                    var value = (ArithExpr)constants[name];
                    congruence.Add(Own(context.MkLe(Own(context.MkInt((-bound).ToString(CultureInfo.InvariantCulture))), value)));
                    congruence.Add(Own(context.MkLt(value, Own(context.MkInt(bound.ToString(CultureInfo.InvariantCulture))))));
                }
            }
            for (var left = 0; left < applied.Length; left++)
            {
                for (var right = left + 1; right < applied.Length; right++)
                {
                    var (function, arguments, _) = _applied[applied[left]];
                    var (other, otherArguments, _) = _applied[applied[right]];
                    if (function != other || arguments.Length != otherArguments.Length)
                    { continue; }
                    congruence.Add(Own(context.MkImplies(
                        Own(context.MkAnd([.. arguments.Select((argument, ordinal) => ((ordinal < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(ordinal)) : (argument is null ? throw new System.ArgumentNullException(nameof(argument)) : (Own(context.MkEq(argument, otherArguments[ordinal]))))))])),
                        Own(context.MkEq(constants[applied[left]], constants[applied[right]])))));
                }
            }
            if (congruence.Count == 0 || !rule.IsImplies)
            { return rule; }
            return Own(context.MkImplies(Own(context.MkAnd([.. congruence, (BoolExpr)rule.Args[0]])), (BoolExpr)rule.Args[1]));
        }

        private Expr Integer(Expr expression)
        {
            if (_converted.TryGetValue(expression.Id, out var converted))
            { return converted; }
            converted = IntegerCore(expression);
            _converted[expression.Id] = converted;
            return converted;
        }

        private Expr IntegerCore(Expr expression)
        {
            _meter.Consume();
            if (expression is BitVecNum number)
            {
                var value = number.BigInteger;
                var size = (int)number.SortSize;
                if (value >= System.Numerics.BigInteger.One << (size - 1))
                { value -= System.Numerics.BigInteger.One << size; }
                return Own(context.MkInt(value.ToString(CultureInfo.InvariantCulture)));
            }
            if (IsRelation(expression))
            {
                var name = expression.FuncDecl.Name.ToString();
                var arguments = expression.Args.Select(Integer).ToImmutableArray();
                if (!_relations.TryGetValue(name, out var relation))
                {
                    relation = context.MkFuncDecl(name, [.. arguments.Select(argument => argument.Sort)], context.BoolSort);
                    _relations.Add(name, relation);
                    _relationOrder.Add(relation);
                }
                return Own(context.MkApp(relation, arguments));
            }
            if (expression.IsConst && expression.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED)
            {
                if (expression.Sort is not (BitVecSort or UninterpretedSort))
                { return expression; }
                var name = expression.FuncDecl.Name.ToString();
                if (!_integers.TryGetValue(name, out var integer))
                {
                    integer = Own(context.MkIntConst(name));
                    _integers.Add(name, integer);
                }
                return integer;
            }
            var operands = expression.Args.Select(Integer).ToImmutableArray();
            if (expression.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED)
            {
                var function = expression.FuncDecl.Name.ToString();
                var key = function + "(" + string.Join(",", operands.Select(operand => operand.Id.ToString(CultureInfo.InvariantCulture))) + ")";
                if (!_applications.TryGetValue(key, out var application))
                {
                    var name = "applied" + _applications.Count.ToString(CultureInfo.InvariantCulture);
                    application = FreshConstant(name, expression);
                    _applications.Add(key, application);
                    _applied.Add(name, (function, operands, expression.Sort is BitVecSort sort ? sort.Size : 0));
                }
                return application;
            }
            var numbers = operands.OfType<ArithExpr>().ToImmutableArray();
            var arithmetic = numbers.Length == operands.Length && operands.Length != 0;
            if (expression.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_ZERO_EXT && arithmetic &&
                expression.Args[0].Sort is BitVecSort extended)
            { return Unsigned(numbers[0], extended.Size); }
            Expr? result = expression.FuncDecl.DeclKind switch
            {
                Z3_decl_kind.Z3_OP_TRUE or Z3_decl_kind.Z3_OP_FALSE => expression,
                Z3_decl_kind.Z3_OP_AND => context.MkAnd([.. operands.Cast<BoolExpr>()]),
                Z3_decl_kind.Z3_OP_OR => context.MkOr([.. operands.Cast<BoolExpr>()]),
                Z3_decl_kind.Z3_OP_NOT => context.MkNot((BoolExpr)operands[0]),
                Z3_decl_kind.Z3_OP_IMPLIES => context.MkImplies((BoolExpr)operands[0], (BoolExpr)operands[1]),
                Z3_decl_kind.Z3_OP_EQ => context.MkEq(operands[0], operands[1]),
                Z3_decl_kind.Z3_OP_ITE => context.MkITE((BoolExpr)operands[0], operands[1], operands[2]),
                Z3_decl_kind.Z3_OP_BADD when arithmetic => context.MkAdd(numbers),
                Z3_decl_kind.Z3_OP_BSUB when arithmetic => context.MkSub(numbers.ToArray()),
                Z3_decl_kind.Z3_OP_BMUL when arithmetic => context.MkMul(numbers),
                Z3_decl_kind.Z3_OP_BNEG when arithmetic => context.MkUnaryMinus(numbers[0]),
                Z3_decl_kind.Z3_OP_SIGN_EXT when arithmetic => operands[0],
                Z3_decl_kind.Z3_OP_SLEQ when arithmetic => context.MkLe(numbers[0], numbers[1]),
                Z3_decl_kind.Z3_OP_SLT when arithmetic => context.MkLt(numbers[0], numbers[1]),
                Z3_decl_kind.Z3_OP_SGEQ when arithmetic => context.MkGe(numbers[0], numbers[1]),
                Z3_decl_kind.Z3_OP_SGT when arithmetic => context.MkGt(numbers[0], numbers[1]),
                Z3_decl_kind.Z3_OP_ULEQ when arithmetic && expression.Args[0].Sort is BitVecSort sort =>
                    context.MkLe(Unsigned(numbers[0], sort.Size), Unsigned(numbers[1], sort.Size)),
                Z3_decl_kind.Z3_OP_ULT when arithmetic && expression.Args[0].Sort is BitVecSort sort =>
                    context.MkLt(Unsigned(numbers[0], sort.Size), Unsigned(numbers[1], sort.Size)),
                Z3_decl_kind.Z3_OP_UGEQ when arithmetic && expression.Args[0].Sort is BitVecSort sort =>
                    context.MkGe(Unsigned(numbers[0], sort.Size), Unsigned(numbers[1], sort.Size)),
                Z3_decl_kind.Z3_OP_UGT when arithmetic && expression.Args[0].Sort is BitVecSort sort =>
                    context.MkGt(Unsigned(numbers[0], sort.Size), Unsigned(numbers[1], sort.Size)),
                _ => null
            };
            if (result != null && (result.Sort.Equals(context.BoolSort) || result.Sort is IntSort || ReferenceEquals(result, expression)))
            { return ReferenceEquals(result, expression) ? expression : Own(result); }
            return Unknown(expression);
        }

        private ArithExpr Unsigned(ArithExpr value, uint width)
        {
            var zero = Own(context.MkInt(0));
            var modulus = Own(context.MkInt((System.Numerics.BigInteger.One << (int)width).ToString(CultureInfo.InvariantCulture)));
            return Own((ArithExpr)context.MkITE(
                Own(context.MkLt(value, zero)),
                Own(context.MkAdd(value, modulus)),
                value));
        }

        private Expr FreshConstant(string name, Expr expression)
        {
            return expression.Sort.Equals(context.BoolSort) ? Own(context.MkBoolConst(name)) : Own(context.MkIntConst(name));
        }

        private Expr Unknown(Expr expression)
        {
            expression = RepositoryParameterGuard.NotNull(expression, nameof(expression));
            var name = "unknown" + _unknownCount.ToString(CultureInfo.InvariantCulture);
            Expr fresh = FreshConstant(name, expression);
            _unknownCount++;
            return fresh;
        }

        private T Own<T>(T expression) where T : Expr
        {
            _meter.Consume();
            return owner.Own(expression);
        }

        private bool IsRelation(Expr expression)
        {
            return expression.IsApp && expression.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED &&
                encoder.RelationNames!.Contains(expression.FuncDecl.Name.ToString());
        }

        private bool ContainsRelation(Expr expression)
        {
            _meter.Consume();
            return IsRelation(expression) || expression.IsApp && expression.Args.Any(ContainsRelation);
        }

        private BoolExpr Atom(BoolExpr fact)
        {
            if (!ContainsRelation(fact) || IsRelation(fact))
            { return fact; }
            var applicationBuilder = ImmutableList.CreateBuilder<Expr>();
            Applications(fact, applicationBuilder);
            var applications = applicationBuilder.ToImmutable();
            var holds = applications.Select(_ => (Expr)Own(context.MkTrue())).ToImmutableArray();
            return Own(context.MkAnd([(BoolExpr)Own(fact.Substitute([.. applications], holds.ToArray())), .. applications.Cast<BoolExpr>()]));
        }

        private void Applications(Expr expression, ImmutableList<Expr>.Builder applications)
        {
            _meter.Consume();
            if (IsRelation(expression))
            {
                if (!applications.Any(application => application.Equals(expression)))
                { applications.Add(expression); }
                return;
            }
            if (expression.IsApp)
            {
                foreach (var argument in expression.Args)
                { Applications(argument, applications); }
            }
            return;
        }

        private IEnumerable<(ImmutableArray<BoolExpr> Guards, BoolExpr Head)> Heads(BoolExpr goal)
        {
            if (!ContainsRelation(goal))
            { return [([Own(context.MkNot(goal))], Own((BoolExpr)context.MkApp(_error!)))]; }
            if (IsRelation(goal))
            { return [([], goal)]; }
            if (goal.IsAnd)
            { return [.. goal.Args.SelectMany(argument => Heads((BoolExpr)argument))]; }
            if (goal.IsImplies && !ContainsRelation(goal.Args[0]))
            { return Guarded((BoolExpr)goal.Args[0], (BoolExpr)goal.Args[1]); }
            if (goal.IsITE && !ContainsRelation(goal.Args[0]))
            {
                var condition = (BoolExpr)goal.Args[0];
                return [.. Guarded(condition, (BoolExpr)goal.Args[1]),
                        .. Guarded(Own(context.MkNot(condition)), (BoolExpr)goal.Args[2])];
            }
            if (goal.IsOr && goal.Args.Count(ContainsRelation) == 1)
            {
                var guards = goal.Args.Where(argument => !ContainsRelation(argument))
                    .Select(argument => Own(context.MkNot((BoolExpr)argument))).ToImmutableArray();
                return [.. Heads((BoolExpr)goal.Args.Single(ContainsRelation)).Select(head => (guards.Concat(head.Guards).ToImmutableArray(), head.Head))];
            }
            throw new UnsupportedIrEncodingException();
        }

        private IEnumerable<(ImmutableArray<BoolExpr> Guards, BoolExpr Head)> Guarded(BoolExpr guard, BoolExpr body)
        {
            return Heads(body).Select(head => (head.Guards.Insert(0, guard), head.Head));
        }

        private (Dictionary<string, Expr> Values, List<string> Order) CollectIntegerConstants(Expr expression)
        {
            var constants = new Dictionary<string, Expr>(StringComparer.Ordinal);
            var order = new List<string>();
            CollectIntegerConstantsCore(expression, constants, order);
            return (constants, order);
        }

        private void CollectIntegerConstantsCore(
            Expr expression, Dictionary<string, Expr> constants, List<string> order)
        {
            _meter.Consume();
            if (expression.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED && !IsRelation(expression) &&
                expression.FuncDecl.Name.ToString() != "error")
            {
                var name = expression.FuncDecl.Name.ToString();
                if (!constants.ContainsKey(name))
                { order.Add(name); }
                constants[name] = expression;
                return;
            }
            foreach (var argument in expression.Args)
            { CollectIntegerConstantsCore(argument, constants, order); }
        }
        private IrTerm? Translate(Expr expression)
        {
            _meter.Consume();
            var arguments = expression.IsApp ? expression.Args.ToImmutableArray() : ImmutableArray<Expr>.Empty;
            var literal = SmtNativeUtilities.DecodeIntegerLiteral(factory, expression, out var nativeKind);
            switch (nativeKind)
            {
                case Z3_decl_kind.Z3_OP_TRUE:
                case Z3_decl_kind.Z3_OP_FALSE:
                    return factory.Boolean(nativeKind == Z3_decl_kind.Z3_OP_TRUE);
                case Z3_decl_kind.Z3_OP_UNINTERPRETED when expression.NumArgs == 0:
                    return _names.TryGetValue(expression.FuncDecl.Name.ToString(), out var state)
                        ? SignedState(state)
                        : null;
            }
            if (literal is not null)
            { return literal; }
            ImmutableArray<IrTerm?> operands = [.. arguments.Select(Translate)];
            return SmtNativeUtilities.ReconstructHornApplication(factory, expression, operands);
        }
        private IrTerm SignedState(IrTerm state)
        {
            return factory.GetTypeInfo(state.Type) is { Kind: IrTypeKind.Integer, Signed: false, Width: var width }
                ? factory.Cast(factory.GetOrCreateIntegerType(width, true), state)
                : state;
        }
    }
}
