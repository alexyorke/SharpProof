namespace SharpProof.Specs;

internal enum SpecInstantiationStatus
{
    Succeeded,
    Failed
}

internal enum SpecInstantiationFailureKind
{
    MissingSubstitution,
    ForeignVariable,
    ForeignIrTerm,
    TypeMismatch,
    UnsupportedValueType,
    InvalidExpression
}

internal sealed partial class SpecInstantiationResult
{
    internal static SpecInstantiationResult Succeeded(
        ImmutableArray<IrTerm> postconditions,
        IrTerm? normalCompletionCondition)
    {

        RepositoryParameterGuard.RequireInitialized(postconditions.IsDefault, nameof(postconditions), "Array must be initialized.");
        return new(
            SpecInstantiationStatus.Succeeded,
            postconditions,
            normalCompletionCondition,
            null);
    }

    internal static SpecInstantiationResult Failed(SpecInstantiationFailure failure)
    {
        failure = RepositoryParameterGuard.NotNull(failure, nameof(failure));
        return new(SpecInstantiationStatus.Failed, [], null, failure);
    }
}

internal static partial class ApiSpecInstantiator
{
    public static SpecInstantiationResult InstantiatePostconditions(
        ApiSpecTemplate template, IrFactory factory,
        IReadOnlyDictionary<SpecVarId, IrTerm> substitutions)
    {
        template = ArgumentNullGuard.NotNull(template, nameof(template));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        substitutions = ArgumentNullGuard.NotNull(
            substitutions, nameof(substitutions));
        var capturedSubstitutions = substitutions.ToImmutableDictionary();

        var variables = template.VariablesById;
        foreach (var substitution in capturedSubstitutions)
        {
            if (!variables.TryGetValue(substitution.Key, out var variable))
            {
                return Failed(
                    SpecInstantiationFailureKind.ForeignVariable,
                    substitution.Key,
                    "The substitution variable does not belong to this template.");
            }

            var failure = ValidateSubstitution(factory, substitution.Value, variable.Type);
            if (failure == SpecInstantiationFailureKind.ForeignIrTerm)
            {
                return Failed(
                    SpecInstantiationFailureKind.ForeignIrTerm,
                    substitution.Key,
                    "The substitution term does not belong to the destination IR factory.");
            }

            if (failure == SpecInstantiationFailureKind.TypeMismatch)
            {
                return Failed(
                    SpecInstantiationFailureKind.TypeMismatch,
                    substitution.Key,
                    "The substitution term type does not match the spec variable type.");
            }
        }
        var instantiation = new Instantiation(factory, capturedSubstitutions,
            template.VariablesBySlot, template.ValidatedTerms);
        IrTerm? normalCompletionCondition = null;
        if (template.Facets.Throws.NormalCompletion is { } declaredCompletion)
        {
            var completion = instantiation.Term(declaredCompletion);
            if (completion.Failure != null)
            {
                return SpecInstantiationResult.Failed(completion.Failure);
            }

            normalCompletionCondition = completion.Term;
        }

        var postconditions = ImmutableArray.CreateBuilder<IrTerm>(template.Postconditions.Length);
        foreach (var postcondition in template.Postconditions)
        {
            var result = instantiation.Term(postcondition.Condition);
            if (result.Failure != null)
            {
                return SpecInstantiationResult.Failed(result.Failure);
            }

            postconditions.Add(result.Term!);
        }
        return SpecInstantiationResult.Succeeded(
            postconditions.MoveToImmutable(),
            normalCompletionCondition);
    }

    private static SpecInstantiationFailureKind? ValidateSubstitution(
        IrFactory factory, IrTerm? term, IrTypeKind expected)
    {
        var lookupFailure = SpecInstantiationFailureKind.ForeignIrTerm;
        try
        {
            if (term == null ||
                !ReferenceEquals(factory.GetTerm(term.Id), term))
            {
                return SpecInstantiationFailureKind.ForeignIrTerm;
            }

            lookupFailure = SpecInstantiationFailureKind.TypeMismatch;
            var info = factory.GetTypeInfo(term.Type);
            return ApiSpecTable.IsSupportedSpecType(expected) && info.Kind == expected
                ? null
                : SpecInstantiationFailureKind.TypeMismatch;
        }
        catch (ArgumentException)
        {
            return lookupFailure;
        }
    }

    private static SpecInstantiationResult Failed(
        SpecInstantiationFailureKind kind, SpecVarId variable, string detail)
    {
        RepositoryParameterGuard.RequireInitialized(variable.IsDefault, nameof(variable), "Value must be initialized.");
        return SpecInstantiationResult.Failed(new SpecInstantiationFailure(kind, variable, detail));
    }

    private sealed partial class Instantiation(
        IrFactory factory,
        ImmutableDictionary<SpecVarId, IrTerm> substitutions,
        ImmutableDictionary<(SpecVariableRole Role, int Ordinal), SpecVariableInfo> variables,
        ImmutableDictionary<SpecTermDeclaration, ValidatedSpecTerm> validatedTerms)
    {
        private readonly ImmutableDictionary<SpecTermDeclaration, ValidatedSpecTerm> _guarded_validatedTerms = validatedTerms ?? throw new System.ArgumentNullException(nameof(validatedTerms));
        private readonly ImmutableDictionary<(SpecVariableRole Role, int Ordinal), SpecVariableInfo> _guarded_variables = variables ?? throw new System.ArgumentNullException(nameof(variables));
        private readonly ImmutableDictionary<SpecVarId, IrTerm> _guarded_substitutions = substitutions ?? throw new System.ArgumentNullException(nameof(substitutions));
        private readonly IrFactory _guarded_factory = factory ?? throw new System.ArgumentNullException(nameof(factory));

        private IrTypeId SpecIntegerType => _guarded_factory.GetOrCreateIntegerType(64, signed: true);

        internal TermResult Term(SpecTermDeclaration term, IrTypeId? integerType = null)
        {
            term = RepositoryParameterGuard.NotNull(term, nameof(term));
            try
            {
                var node = _guarded_validatedTerms[term];
                // Preserve the checked Int64 value established during validation.
                // Still instantiate the operands to check all substitutions, even
                // in a statically unselected branch. Only the result must fit its peer.
                if (node.ArithmeticValue is { } number)
                {
                    foreach (var child in node.Children)
                    {
                        var operand = Term(child);
                        if (operand.Failure != null)
                        {
                            return operand;
                        }
                    }
                    return new(_guarded_factory.Integer(integerType ?? SpecIntegerType, number), null);
                }

                var declaration = node.Declaration;
                // Validation admits exactly these nine kinds. The final
                // case is Length; unknown public declarations never enter a node.
                return declaration switch
                {
                    SpecVariableDeclaration variable => Variable(variable),
                    SpecBooleanDeclaration value => new(_guarded_factory.Boolean(value.Value), null),
                    SpecIntegerDeclaration value => new(_guarded_factory.Integer(integerType ?? SpecIntegerType, value.Value), null),
                    SpecStringDeclaration value => new(_guarded_factory.String(value.Value), null),
                    SpecNullDeclaration value => Null(value),
                    SpecUnaryDeclaration value => Unary(value),
                    SpecBinaryDeclaration value => Binary(value),
                    SpecConditionalDeclaration value => Conditional(value, integerType),
                    _ => Child(((SpecLengthDeclaration)declaration).Value,
                        child => _guarded_factory.Length(child))
                };
            }
            catch (ArgumentException exception)
            {
                return Failure(
                    SpecInstantiationFailureKind.InvalidExpression, null, exception.Message);
            }
        }

        private TermResult Variable(SpecVariableDeclaration variable)
        {
            return _guarded_variables.TryGetValue((variable.Role, variable.Ordinal), out var information) &&
            _guarded_substitutions.TryGetValue(information.Id, out var replacement)
                ? new(replacement, null)
                : Failure(SpecInstantiationFailureKind.MissingSubstitution, information?.Id,
                    "No IR term was supplied for a referenced spec variable.");
        }

        private TermResult Null(SpecNullDeclaration value)
        {
            var type = value.Type switch
            {
                IrTypeKind.String => _guarded_factory.StringType,
                IrTypeKind.Reference => _guarded_factory.ObjectType,
                _ => default
            };
            return type.IsDefault
                ? Failure(SpecInstantiationFailureKind.UnsupportedValueType, null,
                    "A factory-independent sequence null needs a concrete sequence type substitution.")
                : new(_guarded_factory.Null(type), null);
        }

        private TermResult Unary(SpecUnaryDeclaration unary)
        {
            return Child(
                unary.Operand,
                operand => _guarded_factory.Unary(unary.Operator, operand));
        }

        private TermResult Binary(SpecBinaryDeclaration binary)
        {
            var isEquality = binary.Operator is
                IrBinaryOperator.Equal or IrBinaryOperator.NotEqual;
            var failure = ResolvePair(
                binary.Left,
                binary.Right,
                isEquality,
                out var left,
                out var right);
            if (failure is { } result)
            {
                return result;
            }

            if (isEquality && left.Term!.Type != right.Term!.Type)
            {
                return Failure(
                    SpecInstantiationFailureKind.TypeMismatch,
                    null,
                    "The exact instantiated equality operand types do not match.");
            }

            return new(
                _guarded_factory.Binary(binary.Operator, left.Term!, right.Term!),
                null);
        }

        private TermResult Null(SpecNullDeclaration value, IrTerm peer)
        {
            var peerType = _guarded_factory.GetTypeInfo(peer.Type);
            return peerType.Kind == value.Type &&
                   value.Type is
                       IrTypeKind.String or
                       IrTypeKind.Reference or
                       IrTypeKind.Sequence
                ? new(_guarded_factory.Null(peer.Type), null)
                : Failure(SpecInstantiationFailureKind.TypeMismatch, null,
                    "The exact instantiated null operand type does not match its peer.");
        }

        private static bool IsNullOnly(SpecTermDeclaration declaration)
        {
            return declaration is SpecNullDeclaration ||
                   declaration is SpecConditionalDeclaration conditional &&
                   IsNullOnly(conditional.WhenTrue) &&
                   IsNullOnly(conditional.WhenFalse);
        }

        private TermResult NullOnly(SpecTermDeclaration declaration, IrTerm peer)
        {
            if (declaration is SpecNullDeclaration literal)
            {
                return Null(literal, peer);
            }

            var conditional = (SpecConditionalDeclaration)declaration;
            var condition = Term(conditional.Condition);
            if (condition.Failure != null)
            {
                return condition;
            }

            var whenTrue = NullOnly(conditional.WhenTrue, peer);
            if (whenTrue.Failure != null)
            {
                return whenTrue;
            }

            var whenFalse = NullOnly(conditional.WhenFalse, peer);
            return whenFalse.Failure != null
                ? whenFalse
                : new(_guarded_factory.Conditional(
                    condition.Term!, whenTrue.Term!, whenFalse.Term!), null);
        }

        private TermResult Conditional(SpecConditionalDeclaration conditional, IrTypeId? integerType)
        {
            var condition = Term(conditional.Condition);
            if (condition.Failure != null)
            {
                return condition;
            }

            var failure = ResolvePair(
                conditional.WhenTrue,
                conditional.WhenFalse,
                inferNulls: true,
                out var whenTrue,
                out var whenFalse,
                integerType);
            return failure is { } result
                ? result
                : new(_guarded_factory.Conditional(
                    condition.Term!, whenTrue.Term!, whenFalse.Term!), null);
        }

        private IrTypeId? ConcreteIntegerType(SpecTermDeclaration declaration)
        {
            return declaration switch
            {
                SpecVariableDeclaration variable => Variable(variable).Term?.Type,
                SpecLengthDeclaration => _guarded_factory.IntegerType,
                SpecConditionalDeclaration conditional =>
                    ConcreteIntegerType(conditional.WhenTrue) ?? ConcreteIntegerType(conditional.WhenFalse),
                _ => null
            };
        }

        private TermResult? ResolvePair(
            SpecTermDeclaration leftDeclaration,
            SpecTermDeclaration rightDeclaration,
            bool inferNulls,
            out TermResult left,
            out TermResult right,
            IrTypeId? integerType = null)
        {
            // Integer literals have no width in a spec. Both sides must
            // agree with any concrete substitution or length in this pair.
            if (leftDeclaration.Type == IrTypeKind.Integer)
            {
                integerType ??= ConcreteIntegerType(leftDeclaration) ?? ConcreteIntegerType(rightDeclaration) ?? SpecIntegerType;
            }
            if (inferNulls &&
                IsNullOnly(leftDeclaration) &&
                !IsNullOnly(rightDeclaration))
            {
                right = Term(rightDeclaration);
                if (right.Failure != null)
                {
                    left = default;
                    return right;
                }

                left = NullOnly(leftDeclaration, right.Term!);
            }
            else
            {
                left = Term(leftDeclaration, integerType);
                right = default;
            }

            if (left.Failure != null)
            {
                return left;
            }

            if (right.Term == null)
            {
                right = inferNulls &&
                        IsNullOnly(rightDeclaration) &&
                        !IsNullOnly(leftDeclaration)
                    ? NullOnly(rightDeclaration, left.Term!)
                    : Term(rightDeclaration, integerType);
            }

            return right.Failure != null ? right : null;
        }

        private TermResult Child(
            SpecTermDeclaration source, Func<IrTerm, IrTerm> create)
        {
            var child = Term(source);
            return child.Failure == null
                ? new(create(child.Term!), null)
                : child;
        }

        private static TermResult Failure(
            SpecInstantiationFailureKind kind, SpecVarId? variable, string detail)
        {
            return new(null, new SpecInstantiationFailure(kind, variable, detail));
        }
    }

}
