using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Specs;

namespace SharpProof.Specs.Test;

[TestFixture]
internal sealed class ApiSpecValidationTests
{
    private static readonly SpecEvidence Evidence = new(
        SpecEvidenceKind.Documented,
        "spec-validation-test");

    [TestCase(0xD800)]
    [TestCase(0xD801)]
    public void IllFormedUtf16ConstantsAreRejectedBeforeTableDigesting(
        int surrogate)
    {
        var text = new SpecStringDeclaration(
            new string((char)surrogate, 1));
        var declaration = Declaration(
            "ill-formed-" + surrogate,
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [Equal(text, text)]);

        var exception = Assert.Throws<ArgumentException>(() =>
            ApiSpecTable.Create([declaration]));

        Assert.That(
            exception!.Message,
            Does.Contain("well-formed UTF-16"));
    }

    [Test]
    public void WellFormedSurrogatePairsRemainValidSpecConstants()
    {
        var text = new SpecStringDeclaration(char.ConvertFromUtf32(0x10000));
        var declaration = Declaration(
            "well-formed-surrogates",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [Equal(text, text)]);

        Assert.That(
            ApiSpecTable.Create([declaration]).Templates,
            Has.Length.EqualTo(1));
    }

    [Test]
    public void CardinalityFacetMustApplyToTheDeclaredResultType()
    {
        var result = new SpecVariableDeclaration(
            SpecVariableRole.Result,
            -1,
            IrTypeKind.String);
        var nonnegativeLength = new SpecBinaryDeclaration(
            IrBinaryOperator.GreaterThanOrEqual,
            new SpecLengthDeclaration(result),
            new SpecIntegerDeclaration(0),
            IrTypeKind.Boolean);
        var declaration = Declaration(
            "string-cardinality",
            IrTypeKind.String,
            SpecNullness.MaybeNull,
            SpecCardinality.Empty,
            [nonnegativeLength]);

        var exception = Assert.Throws<ArgumentException>(() =>
            ApiSpecTable.Create([declaration]));

        Assert.That(
            exception!.Message,
            Does.Contain("cardinality facet"));
    }

    [Test]
    public void PositiveResultFacetsRequireCompatibleResultTypes()
    {
        var inapplicableNullness = Declaration(
            "integer-nullness",
            IrTypeKind.Integer,
            SpecNullness.NonNull,
            SpecCardinality.NotApplicable,
            []);
        var inapplicableCardinality = Declaration(
            "reference-cardinality",
            IrTypeKind.Reference,
            SpecNullness.NonNull,
            SpecCardinality.Empty,
            []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Assert.Throws<ArgumentException>(() =>
                    ApiSpecTable.Create([inapplicableNullness]))!.Message,
                Does.Contain("nullness facet"));
            Assert.That(
                Assert.Throws<ArgumentException>(() =>
                    ApiSpecTable.Create([inapplicableCardinality]))!.Message,
                Does.Contain("cardinality facet"));
        }
    }

    [Test]
    public void CompatibleNonNullSequenceFacetsPermitTotalLength()
    {
        var result = new SpecVariableDeclaration(
            SpecVariableRole.Result,
            -1,
            IrTypeKind.Sequence);
        var declaration = Declaration(
            "sequence-cardinality",
            IrTypeKind.Sequence,
            SpecNullness.NonNull,
            SpecCardinality.Empty,
            [new SpecBinaryDeclaration(
                IrBinaryOperator.Equal,
                new SpecLengthDeclaration(result),
                new SpecIntegerDeclaration(0),
                IrTypeKind.Boolean)]);

        Assert.That(
            ApiSpecTable.Create([declaration]).Templates,
            Has.Length.EqualTo(1));
    }

    [TestCase(SpecEffect.ReadsReceiverState)]
    [TestCase(SpecEffect.WritesReceiverState)]
    [TestCase(SpecEffect.ReadsArgumentState)]
    [TestCase(SpecEffect.WritesArgumentState)]
    public void RegionalEffectsRequireCompatibleTargetShape(
        SpecEffect effect)
    {
        var declaration = Declaration(
            "incompatible-regional-effect-" + effect,
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [],
            effects: effect);

        Assert.That(
            () => ApiSpecTable.Create([declaration]),
            Throws.ArgumentException.With.Message.Contains(
                "effect facet does not apply to the declared target"));
    }

    [Test]
    public void RegionalEffectsRemainValidForCompatibleTargetShapes()
    {
        var receiver = Declaration(
            "compatible-receiver-effects",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [],
            effects:
                SpecEffect.ReadsReceiverState |
                SpecEffect.WritesReceiverState,
            isStatic: false);
        var argument = Declaration(
            "compatible-argument-effects",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [],
            effects:
                SpecEffect.ReadsArgumentState |
                SpecEffect.WritesArgumentState,
            parameterTypes: [IrTypeKind.Integer]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ApiSpecTable.Create([receiver]).Templates,
                Has.Length.EqualTo(1));
            Assert.That(
                ApiSpecTable.Create([argument]).Templates,
                Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void NormalCompletionMustBeBooleanTotalAndIndependentOfResult()
    {
        var source = Declaration(
            "normal-completion-result",
            IrTypeKind.Boolean,
            SpecNullness.Unknown,
            SpecCardinality.NotApplicable,
            [],
            parameterTypes: [IrTypeKind.Integer]);
        var resultReference = new SpecVariableDeclaration(
            SpecVariableRole.Result,
            -1,
            IrTypeKind.Boolean);
        var invalid = source with
        {
            Facets = source.Facets with
            {
                Throws = source.Facets.Throws with
                {
                    Behavior = SpecThrowBehavior.MayThrow,
                    ExceptionMetadataNames = ["System.Exception"],
                    NormalCompletion = resultReference
                }
            }
        };

        Assert.That(
            () => ApiSpecTable.Create([invalid]),
            Throws.ArgumentException.With.Message.Contains(
                "cannot reference the result"));

        var nonBoolean = source with
        {
            Facets = source.Facets with
            {
                Throws = source.Facets.Throws with
                {
                    Behavior = SpecThrowBehavior.MayThrow,
                    ExceptionMetadataNames = ["System.Exception"],
                    NormalCompletion = new SpecIntegerDeclaration(1)
                }
            }
        };
        Assert.That(
            () => ApiSpecTable.Create([nonBoolean]),
            Throws.ArgumentException.With.Message.Contains(
                "must be boolean"));

        var parameter = new SpecVariableDeclaration(
            SpecVariableRole.Parameter,
            0,
            IrTypeKind.Integer);
        var partial = new SpecBinaryDeclaration(
            IrBinaryOperator.Equal,
            new SpecBinaryDeclaration(
                IrBinaryOperator.Divide,
                parameter,
                new SpecIntegerDeclaration(0),
                IrTypeKind.Integer),
            new SpecIntegerDeclaration(0),
            IrTypeKind.Boolean);
        var nonTotal = source with
        {
            Facets = source.Facets with
            {
                Throws = source.Facets.Throws with
                {
                    Behavior = SpecThrowBehavior.MayThrow,
                    ExceptionMetadataNames = ["System.Exception"],
                    NormalCompletion = partial
                }
            }
        };
        Assert.That(
            () => ApiSpecTable.Create([nonTotal]),
            Throws.ArgumentException.With.Message.Contains(
                "must be total"));
    }

    [Test]
    public void EveryDefinedEffectFlagIsAcceptedForACompatibleTarget()
    {
        var effects = Enum.GetValues<SpecEffect>()
            .Where(static effect => effect != SpecEffect.Unknown)
            .Aggregate(
                SpecEffect.None,
                static (all, effect) => all | effect);
        var declaration = Declaration(
            "all-defined-effects",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [],
            effects,
            isStatic: false,
            parameterTypes: [IrTypeKind.Integer]);

        Assert.That(
            ApiSpecTable.Create([declaration]).Templates,
            Has.Length.EqualTo(1));
    }

    [Test]
    public void UndefinedEffectFlagsAreRejected()
    {
        var declaration = Declaration(
            "undefined-effect",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [],
            (SpecEffect)(1 << 12));

        Assert.That(
            () => ApiSpecTable.Create([declaration]),
            Throws.ArgumentException.With.Message.Contains(
                "effect facet contains undefined flags"));
    }

    [Test]
    public void StaticallyUnreachablePartialBranchesAreTotal()
    {
        var partial = PartialDivision();
        var declaration = Declaration(
            "unreachable-partial",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [
                new SpecBinaryDeclaration(
                    IrBinaryOperator.AndAlso,
                    new SpecBooleanDeclaration(false),
                    partial,
                    IrTypeKind.Boolean),
                new SpecBinaryDeclaration(
                    IrBinaryOperator.OrElse,
                    new SpecBooleanDeclaration(true),
                    partial,
                    IrTypeKind.Boolean),
                new SpecConditionalDeclaration(
                    new SpecBooleanDeclaration(true),
                    new SpecBooleanDeclaration(true),
                    partial,
                    IrTypeKind.Boolean),
                new SpecConditionalDeclaration(
                    new SpecBooleanDeclaration(false),
                    partial,
                    new SpecBooleanDeclaration(true),
                    IrTypeKind.Boolean)
            ]);

        Assert.That(
            ApiSpecTable.Create([declaration]).Templates,
            Has.Length.EqualTo(1));
    }

    [Test]
    public void StaticallyReachablePartialBranchesRemainNonTotal()
    {
        var partial = PartialDivision();
        var reached = ImmutableArray.Create<SpecTermDeclaration>(
            new SpecBinaryDeclaration(
                IrBinaryOperator.AndAlso,
                new SpecBooleanDeclaration(true),
                partial,
                IrTypeKind.Boolean),
            new SpecBinaryDeclaration(
                IrBinaryOperator.OrElse,
                new SpecBooleanDeclaration(false),
                partial,
                IrTypeKind.Boolean),
            new SpecConditionalDeclaration(
                new SpecBooleanDeclaration(true),
                partial,
                new SpecBooleanDeclaration(true),
                IrTypeKind.Boolean)
        );

        using (Assert.EnterMultipleScope())
        {
            foreach (var condition in reached)
            {
                var declaration = Declaration(
                    "reachable-partial-" + condition.GetType().Name +
                    reached.IndexOf(condition),
                    resultType: null,
                    SpecNullness.NotApplicable,
                    SpecCardinality.NotApplicable,
                    [condition]);
                Assert.Throws<ArgumentException>(() =>
                    ApiSpecTable.Create([declaration]));
            }
        }
    }

    [Test]
    public async Task SharedTermDagValidationRejectsInvalidRootWithinBound()
    {
        SpecTermDeclaration condition = new SpecBooleanDeclaration(true);
        for (var depth = 0; depth < 40; depth++)
        {
            condition = new SpecBinaryDeclaration(
                IrBinaryOperator.AndAlso,
                condition,
                condition,
                IrTypeKind.Boolean);
        }

        var invalidRoot = new SpecBinaryDeclaration(
            IrBinaryOperator.Equal,
            condition,
            new SpecIntegerDeclaration(0),
            IrTypeKind.Boolean);
        var declaration = Declaration(
            "shared-dag",
            resultType: null,
            SpecNullness.NotApplicable,
            SpecCardinality.NotApplicable,
            [invalidRoot]);
        var validation = Task.Run(() =>
            Assert.Throws<ArgumentException>(() =>
                ApiSpecTable.Create([declaration])));

        var exception = await validation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(
            exception!.Message,
            Does.Contain("Invalid binary spec expression types"));
    }

    [Test]
    public void InvalidExpressionShapesCannotEnterTrustedSpecTables()
    {
        void Reject(SpecTermDeclaration term, string witness, string message)
        {
            System.ArgumentNullException.ThrowIfNull(message);
            System.ArgumentNullException.ThrowIfNull(term);
            System.ArgumentNullException.ThrowIfNull(witness);
            var declaration = Declaration(
                witness, null, SpecNullness.NotApplicable,
                SpecCardinality.NotApplicable, [term]);
            Assert.That(() => ApiSpecTable.Create([declaration]),
                Throws.ArgumentException.With.Message.Contains(message));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Equal(null!, new SpecIntegerDeclaration(1)),
                Throws.ArgumentNullException);
            Reject(Equal(
                    new SpecVariableDeclaration(
                        SpecVariableRole.Parameter, 0, IrTypeKind.Integer),
                    new SpecIntegerDeclaration(1)),
                "unavailable-parameter", "unavailable variable slot");
            var wrongType = Declaration(
                "mistyped-parameter", null,
                SpecNullness.NotApplicable, SpecCardinality.NotApplicable,
                [Equal(
                    new SpecVariableDeclaration(
                        SpecVariableRole.Parameter, 0, IrTypeKind.String),
                    new SpecStringDeclaration("valid"))],
                parameterTypes: [IrTypeKind.Integer]);
            Assert.That(() => ApiSpecTable.Create([wrongType]),
                Throws.ArgumentException.With.Message.Contains(
                    "spec variable declaration has the wrong type"));
            Assert.That(() => new SpecStringDeclaration(null!),
                Throws.ArgumentNullException);
            Reject(Equal(new SpecNullDeclaration(IrTypeKind.Integer),
                    new SpecIntegerDeclaration(1)),
                "nonnullable-null", "Null requires a nullable spec type");
            Reject(Equal(new SpecLengthDeclaration(new SpecIntegerDeclaration(1)),
                    new SpecIntegerDeclaration(1)),
                "integer-length", "Length requires a string or sequence");
            Reject(new SpecUnaryDeclaration(
                    IrUnaryOperator.Not, new SpecIntegerDeclaration(1),
                    IrTypeKind.Boolean),
                "integer-not", "Invalid unary spec expression types");
            Reject(new SpecBinaryDeclaration(
                    IrBinaryOperator.Equal, new SpecIntegerDeclaration(1),
                    new SpecIntegerDeclaration(1), IrTypeKind.Integer),
                "incorrect-binary-result", "binary spec result type is incorrect");
            Reject(new SpecConditionalDeclaration(
                    new SpecIntegerDeclaration(1), new SpecBooleanDeclaration(true),
                    new SpecBooleanDeclaration(false), IrTypeKind.Boolean),
                "integer-condition", "Invalid conditional spec expression types");
            var valid = Declaration(
                "valid-constant-equality", null,
                SpecNullness.NotApplicable, SpecCardinality.NotApplicable,
                [Equal(new SpecIntegerDeclaration(1), new SpecIntegerDeclaration(1))]);
            Assert.That(ApiSpecTable.Create([valid]).Templates, Has.Length.EqualTo(1));
        }
    }

    // A record's init accessor accepts what its constructor refuses, so a null operand or constant can
    // be forged with a `with` expression; the table validates it where it would have been read.
    [Test]
    public void NullsForgedPastTheConstructorsCannotEnterTrustedSpecTables()
    {
        var operand = new SpecUnaryDeclaration(IrUnaryOperator.Not, new SpecBooleanDeclaration(true), IrTypeKind.Boolean) with { Operand = null! };
        var text = new SpecStringDeclaration("forged") with { Value = null! };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ApiSpecTable.Create([Declaration("forged-operand", null, SpecNullness.NotApplicable, SpecCardinality.NotApplicable, [operand])]),
                Throws.ArgumentException.With.Message.Contains("cannot contain null"));
            Assert.That(() => ApiSpecTable.Create([Declaration("forged-string", null, SpecNullness.NotApplicable, SpecCardinality.NotApplicable, [Equal(text, text)])]),
                Throws.ArgumentException.With.Message.Contains("String constants cannot be null"));
        }
    }

    [Test]
    public void UnknownPublicSpecTermCannotEnterTrustedSpecTables()
    {
        var unknown = Declaration(
            "unknown-public-term", null,
            SpecNullness.NotApplicable, SpecCardinality.NotApplicable,
            [new UnknownSpecTermDeclaration()]);
        var valid = Declaration(
            "known-boolean-term", null,
            SpecNullness.NotApplicable, SpecCardinality.NotApplicable,
            [new SpecBooleanDeclaration(true)]);

        using (Assert.EnterMultipleScope())
        {
            var exception = Assert.Throws<ArgumentException>(() => ApiSpecTable.Create([unknown]));
            Assert.That(exception!.ParamName, Is.EqualTo("declaration"));
            Assert.That(exception.Message, Does.Contain(
                "Unsupported spec expression declaration"));
            Assert.That(ApiSpecTable.Create([valid]).Templates, Has.Length.EqualTo(1));
        }
    }

    private sealed record UnknownSpecTermDeclaration()
        : SpecTermDeclaration(IrTypeKind.Boolean);

    private static SpecBinaryDeclaration Equal(
        /* SPINT001: all values valid - Null is passed through to exercise invalid spec declarations. */ SpecTermDeclaration left,
        /* SPINT001: all values valid - Null is passed through to exercise invalid spec declarations. */ SpecTermDeclaration right)
    {
        return new SpecBinaryDeclaration(
            IrBinaryOperator.Equal,
            left,
            right,
            IrTypeKind.Boolean);
    }

    private static SpecBinaryDeclaration PartialDivision()
    {
        return Equal(
            new SpecBinaryDeclaration(
                IrBinaryOperator.Divide,
                new SpecIntegerDeclaration(1),
                new SpecIntegerDeclaration(0),
                IrTypeKind.Integer),
            new SpecIntegerDeclaration(0));
    }

    private static ApiSpecDeclaration Declaration(
        string witness,
        IrTypeKind? resultType,
        SpecNullness nullness,
        SpecCardinality cardinality,
        ImmutableArray<SpecTermDeclaration> postconditions,
        SpecEffect effects = SpecEffect.Unknown,
        bool isStatic = true,
        ImmutableArray<IrTypeKind>? parameterTypes = null)
    {

        System.ArgumentNullException.ThrowIfNull(witness);
        if (postconditions.IsDefault)
        {
            throw new System.ArgumentException("Array must be initialized.", nameof(postconditions));
        }
        return new ApiSpecDeclaration(
            new ApiSpecTarget(
                witness,
                "M:Missing.Validation." + witness,
                "Missing.Validation",
                SpecTargetMemberKind.Method,
                witness,
                isStatic,
                0,
                isStatic ? null : IrTypeKind.Reference,
                parameterTypes ?? [],
                resultType,
                [new ApiSpecAssemblyIdentity("Missing", string.Empty)]),
            new ApiSpecFacets(
                new SpecEffectFacet(effects, Evidence),
                new SpecAllocationFacet(
                    SpecAllocationBehavior.Unknown,
                    Evidence),
                new SpecThrowFacet(
                    SpecThrowBehavior.Unknown,
                    [],
                    Evidence),
                new SpecNullnessFacet(nullness, Evidence),
                new SpecCardinalityFacet(
                    cardinality,
                    null,
                    Evidence)),
            [.. postconditions.Select(condition =>
                new SpecPostconditionDeclaration(condition, Evidence))]);
    }
}
