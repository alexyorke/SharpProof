using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
internal sealed class IrKernelTests
{
    [Test]
    public void FactoryInternsStringsTypesMembersAndLiteralTerms()
    {
        var factory = new IrFactory();
        var firstString = factory.InternString("value");
        var typeIdentity = factory.CreateIdentity();
        var memberIdentity = factory.CreateIdentity();
        var firstType = factory.GetOrCreateReferenceType(
            typeIdentity,
            "Widget");
        var firstSequence = factory.GetOrCreateSequenceType(firstType);
        var firstMember = factory.GetOrCreateMember(
            memberIdentity,
            firstType,
            "Create",
            firstSequence,
            isStatic: true,
            factory.IntegerType);

        Assert.That(factory.InternString("value"), Is.EqualTo(firstString));
        Assert.That(
            factory.GetOrCreateReferenceType(typeIdentity, "Widget"),
            Is.EqualTo(firstType));
        Assert.That(
            factory.GetOrCreateSequenceType(firstType),
            Is.EqualTo(firstSequence));
        Assert.That(
            factory.GetOrCreateMember(
                memberIdentity,
                firstType,
                "Create",
                firstSequence,
                isStatic: true,
                factory.IntegerType),
            Is.EqualTo(firstMember));
        Assert.That(factory.Integer(42), Is.SameAs(factory.Integer(42)));
        Assert.That(factory.String("same"), Is.SameAs(factory.String("same")));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.InternExternalIdentity(
                "semantic-key",
                StringComparer.Ordinal)));
    }

    [Test]
    public void StructuralTermsAreReferenceIdenticalAndConstantsFoldCentrally()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var first = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(variable),
            factory.Integer(1));
        var second = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(variable),
            factory.Integer(1));

        Assert.That(second, Is.SameAs(first));
        Assert.That(
            factory.Binary(
                IrBinaryOperator.Add,
                factory.Integer(2),
                factory.Integer(3)),
            Is.SameAs(factory.Integer(5)));
        Assert.That(
            factory.Binary(
                IrBinaryOperator.StringConcat,
                factory.String("sharp"),
                factory.String("proof")),
            Is.SameAs(factory.String("sharpproof")));
        Assert.That(
            factory.Unary(IrUnaryOperator.Not, factory.Boolean(false)),
            Is.SameAs(factory.Boolean(true)));
    }

    [Test]
    public void StringEqualityComparesContentAndNullness()
    {
        var factory = new IrFactory();
        var left = factory.CreateVariable("left", factory.StringType);
        var right = factory.CreateVariable("right", factory.StringType);
        var equal = factory.Binary(IrBinaryOperator.StringEquals, factory.Variable(left), factory.Variable(right));
        var reference = factory.Binary(IrBinaryOperator.Equal, factory.Variable(left), factory.Variable(right));
        var interpreter = new IrInterpreter(factory);
        bool Evaluate(IrTerm term, IrValue a, IrValue b)
        {
            System.ArgumentNullException.ThrowIfNull(a);
            System.ArgumentNullException.ThrowIfNull(b);
            System.ArgumentNullException.ThrowIfNull(term);
            return interpreter.Evaluate(term, global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(left, a).SetItem(right, b)).Value!.Boolean;
        }
        var text = factory.CreateStringValue(new string('a', 2));
        var copy = factory.CreateStringValue(new string('a', 2));
        var nil = factory.CreateNullValue(factory.StringType);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Evaluate(equal, text, copy), Is.True);
            Assert.That(Evaluate(equal, text, factory.CreateStringValue("ab")), Is.False);
            Assert.That(Evaluate(equal, nil, nil), Is.True);
            Assert.That(Evaluate(equal, text, nil), Is.False);
            Assert.That(Evaluate(equal, nil, text), Is.False);
            // Total equality on strings is reference identity.
            Assert.That(Evaluate(reference, text, copy), Is.False);
            Assert.That(factory.Binary(IrBinaryOperator.StringEquals, factory.String("ab"), factory.String("ab")),
                Is.SameAs(factory.Boolean(true)));
            Assert.That(factory.Binary(IrBinaryOperator.StringEquals, factory.String("ab"), factory.String("ba")),
                Is.SameAs(factory.Boolean(false)));
            Assert.That(factory.Binary(IrBinaryOperator.StringEquals, factory.Null(factory.StringType), factory.String("")),
                Is.SameAs(factory.Boolean(false)));
        }
    }

    [Test]
    public void EqualityOfIdenticalOperandsIsNotFolded()
    {
        var factory = new IrFactory();
        var divisor =
            factory.CreateVariable("divisor", factory.IntegerType);
        var quotient = factory.Binary(
            IrBinaryOperator.Divide,
            factory.Integer(1),
            factory.Variable(divisor));
        var equal = factory.Binary(
            IrBinaryOperator.Equal,
            quotient,
            quotient);
        var notEqual = factory.Binary(
            IrBinaryOperator.NotEqual,
            quotient,
            quotient);
        var variables = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(divisor, factory.CreateIntegerValue(0));
        var interpreter = new IrInterpreter(factory);

        var equalResult = interpreter.Evaluate(equal, variables);
        var notEqualResult = interpreter.Evaluate(notEqual, variables);

        Assert.That(equal, Is.TypeOf<IrBinaryTerm>());
        Assert.That(notEqual, Is.TypeOf<IrBinaryTerm>());
        // Total division by zero is defined, so both comparisons evaluate.
        Assert.That(equalResult.Value!.Boolean, Is.True);
        Assert.That(notEqualResult.Value!.Boolean, Is.False);
    }

    [Test]
    public void IdenticalConditionalBranchesAreNotFolded()
    {
        var factory = new IrFactory();
        var divisor =
            factory.CreateVariable("divisor", factory.IntegerType);
        var condition = factory.Binary(
            IrBinaryOperator.GreaterThan,
            factory.Binary(
                IrBinaryOperator.Divide,
                factory.Integer(1),
                factory.Variable(divisor)),
            factory.Integer(0));
        var conditional = factory.Conditional(
            condition,
            factory.Integer(7),
            factory.Integer(7));

        var result = new IrInterpreter(factory).Evaluate(
            conditional,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(divisor, factory.CreateIntegerValue(0)));

        Assert.That(conditional, Is.TypeOf<IrConditionalTerm>());
        Assert.That(result.Value!.Integer, Is.EqualTo(7));
    }

    [Test]
    public void InterpreterMemoizesSharedDagOnlyWithinOneEnvironment()
    {
        var factory = new IrFactory();
        var wide = factory.GetOrCreateIntegerType(64, signed: true);
        var variable = factory.CreateVariable("value", wide);
        IrTerm term = factory.Variable(variable);
        for (var depth = 0; depth < 60; depth++)
        {
            term = factory.Binary(IrBinaryOperator.Add, term, term);
        }

        var interpreter = new IrInterpreter(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var first = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(variable, factory.CreateIntegerValue(wide, 1)),
            timeout.Token);
        var second = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(variable, factory.CreateIntegerValue(wide, 2)),
            timeout.Token);

        Assert.That(first.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(first.Value!.Integer, Is.EqualTo(1L << 60));
        Assert.That(second.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(second.Value!.Integer, Is.EqualTo(1L << 61));
    }

    [Test]
    public async Task InterpreterHonorsPreCanceledEvaluation()
    {
        var factory = new IrFactory();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.Throws<OperationCanceledException>(
            (Action)(() => new IrInterpreter(factory).Evaluate(
                factory.Integer(1), variables: null,
                cancellationToken: cancellation.Token)));
    }

    [Test]
    public void IdentifiersAndTermsAreScopedToTheirFactory()
    {
        var first = new IrFactory();
        var second = new IrFactory();
        var firstVariable =
            first.CreateVariable("value", first.IntegerType);
        var secondVariable =
            second.CreateVariable("value", second.IntegerType);

        Assert.That(first.IntegerType.Value, Is.EqualTo(second.IntegerType.Value));
        Assert.That(first.IntegerType, Is.Not.EqualTo(second.IntegerType));
        Assert.That(firstVariable.Value, Is.EqualTo(secondVariable.Value));
        Assert.That(firstVariable, Is.Not.EqualTo(secondVariable));
        Assert.Throws<ArgumentException>(
            (Action)(() => first.Variable(secondVariable)));
        Assert.Throws<ArgumentException>(
            (Action)(() => first.Binary(
                IrBinaryOperator.Add,
                first.Integer(1),
                second.Integer(2))));
        Assert.Throws<ArgumentException>(
            (Action)(() => new IrInterpreter(first).Evaluate(second.Integer(1))));
        Assert.Throws<ArgumentException>(
            (Action)(() => new IrPrinter(first).Print(second.Integer(1))));
    }

    [Test]
    public void FactoryRejectsIllTypedTermsAtConstruction()
    {
        var factory = new IrFactory();
        var sequenceType =
            factory.GetOrCreateSequenceType(factory.IntegerType);
        var sequence =
            factory.CreateVariable("values", sequenceType);

        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Unary(
                IrUnaryOperator.Not,
                factory.Integer(1))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Binary(
                IrBinaryOperator.Add,
                factory.Boolean(true),
                factory.Boolean(false))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Conditional(
                factory.Integer(1),
                factory.Integer(2),
                factory.Integer(3))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Conditional(
                factory.Boolean(true),
                factory.Integer(2),
                factory.Boolean(false))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Null(factory.IntegerType)));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.Length(factory.Integer(1))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.SequenceAccess(
                factory.Variable(sequence),
                factory.Boolean(false))));
        Assert.Throws<ArgumentException>(
            (Action)(() => factory.CreateSequenceValue(
                sequenceType,
                [factory.CreateBooleanValue(true)])));
    }

    [Test]
    public void FactoryRejectsInvalidPublicArgumentsAndOperators()
    {
        var factory = new IrFactory();
        var referenceType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Reference");

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.InternExternalIdentity<object>(
                    null!,
                    EqualityComparer<object>.Default)));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.InternExternalIdentity(
                    new object(),
                    (IEqualityComparer<object>)null!)));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.InternString(null!)));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.CreateStringValue(null!)));
            Assert.Throws<ArgumentNullException>(
                (Action)(() =>
                    factory.CreateReferenceValue(referenceType, null!)));
            Assert.Throws<ArgumentException>(
                (Action)(() =>
                    factory.CreateReferenceValue(
                        factory.IntegerType,
                        new object())));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.CreateSequenceValue(
                    factory.GetOrCreateSequenceType(factory.IntegerType),
                    null!)));
            Assert.Throws<ArgumentException>(
                (Action)(() =>
                    factory.CreateSequenceValue(factory.IntegerType, [])));
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => factory.Unary(
                    (IrUnaryOperator)int.MaxValue,
                    factory.Boolean(true))));
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => factory.Binary(
                    (IrBinaryOperator)int.MaxValue,
                    factory.Integer(1),
                    factory.Integer(2))));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.Unary(
                    IrUnaryOperator.Not,
                    null!)));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.Binary(
                    IrBinaryOperator.Add,
                    null!,
                    factory.Integer(1))));
            Assert.Throws<ArgumentNullException>(
                (Action)(() => factory.Binary(
                    IrBinaryOperator.Add,
                    factory.Integer(1),
                    null!)));
        }
    }

    [Test]
    public void InstanceMembersRejectMismatchedReceiverTypesEverywhere()
    {
        var factory = new IrFactory();
        var boxType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Box");
        var otherType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Other");
        var other = factory.CreateVariable("other", otherType);
        var receiver = factory.Variable(other);
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            boxType,
            "Read",
            factory.IntegerType,
            isStatic: false);
        var operation = factory.CreateOperation("read");
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");

        Assert.Throws<ArgumentException>(
            (Action)(() => factory.PureOpaque(member, receiver)));
        Assert.Throws<ArgumentException>(
            (Action)(() => builder.MemberLocation(member, receiver)));
        Assert.Throws<ArgumentException>(
            (Action)(() => builder.Call(
                entry,
                operation,
                target: null,
                member,
                receiver)));
    }

    [Test]
    public void PureOpaqueCallsHashConsButImpureOccurrencesRemainDistinct()
    {
        var factory = new IrFactory();
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            "Read",
            factory.IntegerType,
            isStatic: true,
            factory.IntegerType);
        var argument = factory.Integer(3);

        var firstPure =
            factory.PureOpaque(member, receiver: null, argument);
        var secondPure =
            factory.PureOpaque(member, receiver: null, argument);
        var firstOperation = factory.CreateOperation("first call");
        var secondOperation = factory.CreateOperation("second call");
        var firstImpure = factory.ImpureOpaque(
            firstOperation,
            member,
            receiver: null,
            argument);
        var secondImpure = factory.ImpureOpaque(
            secondOperation,
            member,
            receiver: null,
            argument);

        Assert.That(secondPure, Is.SameAs(firstPure));
        Assert.That(firstPure.Purity, Is.EqualTo(IrOpaquePurity.Pure));
        Assert.That(secondImpure, Is.Not.SameAs(firstImpure));
        Assert.That(firstImpure.Operation, Is.EqualTo(firstOperation));
        Assert.That(secondImpure.Operation, Is.EqualTo(secondOperation));
    }

    [Test]
    public void VariablesWithTheSameNameRemainDistinctDuringSubstitution()
    {
        var factory = new IrFactory();
        var first =
            factory.CreateVariable("value", factory.IntegerType);
        var second =
            factory.CreateVariable("value", factory.IntegerType);
        var root = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(first),
            factory.Variable(second));

        var substituted = IrSubstitution.Substitute(
            factory,
            root,
            first,
            factory.Integer(5));
        var evaluation = new IrInterpreter(factory).Evaluate(
            substituted,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(second, factory.CreateIntegerValue(7)));

        Assert.That(first, Is.Not.EqualTo(second));
        Assert.That(
            substituted,
            Is.SameAs(factory.Binary(
                IrBinaryOperator.Add,
                factory.Integer(5),
                factory.Variable(second))));
        Assert.That(evaluation.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(evaluation.Value!.Integer, Is.EqualTo(12));
    }

    [Test]
    public void SubstitutionRewritesOpaqueOperandsAndPreservesOperationIdentity()
    {
        var factory = new IrFactory();
        var receiverType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Box");
        var receiver =
            factory.CreateVariable("box", receiverType);
        var argument =
            factory.CreateVariable("value", factory.IntegerType);
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            receiverType,
            "Read",
            factory.IntegerType,
            isStatic: false,
            factory.IntegerType);
        var operation = factory.CreateOperation("call");
        var root = factory.ImpureOpaque(
            operation,
            member,
            factory.Variable(receiver),
            factory.Variable(argument));

        var substituted = IrSubstitution.Substitute(
            factory,
            root,
            ImmutableDictionary<IrVarId, IrTerm>.Empty.SetItem(receiver, factory.Null(receiverType)).SetItem(argument, factory.Integer(4)));

        Assert.That(substituted, Is.TypeOf<IrOpaqueTerm>());
        var opaque = (IrOpaqueTerm)substituted;
        Assert.That(opaque.Purity, Is.EqualTo(IrOpaquePurity.Impure));
        Assert.That(opaque.Operation, Is.EqualTo(operation));
        Assert.That(opaque.Receiver, Is.SameAs(factory.Null(receiverType)));
        Assert.That(opaque.Arguments.Single(), Is.SameAs(factory.Integer(4)));
    }

    [Test]
    public void SubstitutionIsSimultaneousAndAnEmptyMapPreservesIdentity()
    {
        var factory = new IrFactory();
        var first =
            factory.CreateVariable("first", factory.IntegerType);
        var second =
            factory.CreateVariable("second", factory.IntegerType);
        var root = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(first),
            factory.Variable(second));

        var unchanged = IrSubstitution.Substitute(
            factory,
            root,
            ImmutableDictionary<IrVarId, IrTerm>.Empty);
        var substituted = IrSubstitution.Substitute(
            factory,
            root,
            ImmutableDictionary<IrVarId, IrTerm>.Empty.SetItem(first, factory.Variable(second)).SetItem(second, factory.Integer(1)));

        Assert.That(unchanged, Is.SameAs(root));
        Assert.That(
            substituted,
            Is.SameAs(factory.Binary(
                IrBinaryOperator.Add,
                factory.Variable(second),
                factory.Integer(1))));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SubstitutionRejectsRepeatedKeysEvenWithIdenticalReplacementTerms(bool many)
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var root = factory.Variable(variable);
        var replacements = new RepeatedReplacementMap(variable, factory.Integer(7));

        if (many)
        {
            Assert.Throws<ArgumentException>((Action)(() => IrSubstitution.SubstituteMany(factory, [root], replacements)));
        }
        else
        {
            Assert.Throws<ArgumentException>((Action)(() => IrSubstitution.Substitute(factory, root, replacements)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SubstituteManyUsesTheRootsItValidated(bool hasReplacement)
    {
        var factory = new IrFactory();
        var foreignFactory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var root = factory.Variable(variable);
        var foreignRoot = foreignFactory.Integer(9);
        var changingRoots = new ChangingIrTermList(root, foreignRoot);
        IReadOnlyDictionary<IrVarId, IrTerm> replacements = hasReplacement
            ? ImmutableDictionary<IrVarId, IrTerm>.Empty.SetItem(variable, factory.Integer(7))
            : ImmutableDictionary<IrVarId, IrTerm>.Empty;

        var result = IrSubstitution.SubstituteMany(
            factory,
            changingRoots,
            replacements);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changingRoots.EnumerationCount, Is.EqualTo(1));
            Assert.That(result, Has.Length.EqualTo(1));
            Assert.That(
                result[0],
                Is.SameAs(hasReplacement ? factory.Integer(7) : root));
        }

        var stableResult = IrSubstitution.SubstituteMany(
            factory,
            ImmutableArray.Create(root),
            replacements);
        Assert.That(
            stableResult[0],
            Is.SameAs(hasReplacement ? factory.Integer(7) : root));
    }

    [Test]
    public void SubstitutionPreservesUnchangedCompositeSubtrees()
    {
        var factory = new IrFactory();
        var first =
            factory.CreateVariable("first", factory.IntegerType);
        var second =
            factory.CreateVariable("second", factory.IntegerType);
        var unchangedBranch = factory.Binary(
            IrBinaryOperator.Multiply,
            factory.Variable(second),
            factory.Integer(2));
        var root = factory.Binary(
            IrBinaryOperator.Add,
            factory.Variable(first),
            unchangedBranch);

        var substituted = IrSubstitution.Substitute(
            factory,
            root,
            first,
            factory.Integer(1));

        Assert.That(substituted, Is.Not.SameAs(root));
        Assert.That(
            ((IrBinaryTerm)substituted).Right,
            Is.SameAs(unchangedBranch));
    }

    [Test]
    public void SubstitutionRejectsWrongTypesAndForeignTerms()
    {
        var factory = new IrFactory();
        var foreign = new IrFactory();
        var variable =
            factory.CreateVariable("value", factory.IntegerType);

        Assert.Throws<ArgumentException>(
            (Action)(() => IrSubstitution.Substitute(
                factory,
                factory.Variable(variable),
                variable,
                factory.Boolean(true))));
        Assert.Throws<ArgumentException>(
            (Action)(() => IrSubstitution.Substitute(
                factory,
                foreign.Integer(1),
                variable,
                factory.Integer(2))));
        Assert.Throws<ArgumentException>(
            (Action)(() => IrSubstitution.Substitute(
                factory,
                factory.Variable(variable),
                variable,
                foreign.Integer(2))));
    }

    [Test]
    public void PrinterIsCanonicalAcrossSourceNamesAndEscapesStrings()
    {
        var firstFactory = new IrFactory();
        var first = CreatePrintableTerm(
            firstFactory,
            "source flag",
            "source text");
        var secondFactory = new IrFactory();
        var second = CreatePrintableTerm(
            secondFactory,
            "renamed flag",
            "renamed text");

        var firstText = new IrPrinter(firstFactory).Print(first);
        var secondText = new IrPrinter(secondFactory).Print(second);

        Assert.That(
            firstText,
            Is.EqualTo(
                "(v0 ? (\"line\\n\\\"x\\\"\" ++ v1) : \"fallback\")"));
        Assert.That(secondText, Is.EqualTo(firstText));
    }

    [Test]
    public void PrinterEscapesTypeNamesAndIncludesTypeIdentity()
    {
        var factory = new IrFactory();
        var first = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(), "Widget\n\"One\"");
        var second = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(), "Widget\n\"One\"");

        var firstText = new IrPrinter(factory).Print(factory.Null(first));
        var secondText = new IrPrinter(factory).Print(factory.Null(second));

        Assert.That(firstText, Does.Not.Contain("\n"));
        Assert.That(firstText, Does.Contain("\\n"));
        Assert.That(firstText, Does.Contain("\\\"One\\\""));
        Assert.That(secondText, Is.Not.EqualTo(firstText));
    }

    [Test]
    public void PrinterRejectsTermsBeyondItsFormattingDepthLimit()
    {
        var factory = new IrFactory();
        var variable = factory.Variable(
            factory.CreateVariable("value", factory.IntegerType));
        IrTerm term = variable;
        for (var index = 0; index < 2048; index++)
        {
            term = factory.Binary(IrBinaryOperator.Add, term, variable);
        }

        var printer = new IrPrinter(factory);
        var exception = Assert.Throws<InvalidOperationException>(
            (Action)(() => printer.Print(term)));

        Assert.That(exception!.Message, Does.Contain("formatting depth"));
        Assert.That(printer.Print(factory.Integer(1)), Is.EqualTo("1"));
    }

    [TestCase(IrUnaryOperator.Not, IrTypeKind.Boolean, "(!v0)")]
    [TestCase(IrUnaryOperator.Negate, IrTypeKind.Integer, "(-v0)")]
    public void UnaryOperatorMetadataPreservesTypesKeysAndTokens(
        IrUnaryOperator @operator,
        IrTypeKind operandKind,
        string expectedText)
    {
        System.ArgumentNullException.ThrowIfNull(expectedText);
        var factory = new IrFactory();
        var type = operandKind == IrTypeKind.Boolean
            ? factory.BooleanType
            : factory.IntegerType;
        var operand = factory.Variable(factory.CreateVariable("value", type));

        var first = factory.Unary(@operator, operand);
        var second = factory.Unary(@operator, operand);

        Assert.That(second, Is.SameAs(first));
        Assert.That(new IrPrinter(factory).Print(first), Is.EqualTo(expectedText));
    }

    [TestCase(IrBinaryOperator.Add, IrTypeKind.Integer, "+")]
    [TestCase(IrBinaryOperator.Subtract, IrTypeKind.Integer, "-")]
    [TestCase(IrBinaryOperator.Multiply, IrTypeKind.Integer, "*")]
    [TestCase(IrBinaryOperator.Divide, IrTypeKind.Integer, "/")]
    [TestCase(IrBinaryOperator.Remainder, IrTypeKind.Integer, "%")]
    [TestCase(IrBinaryOperator.BitwiseAnd, IrTypeKind.Integer, "&")]
    [TestCase(IrBinaryOperator.ShiftLeft, IrTypeKind.Integer, "<<")]
    [TestCase(IrBinaryOperator.ShiftRight, IrTypeKind.Integer, ">>")]
    [TestCase(IrBinaryOperator.BitwiseOr, IrTypeKind.Integer, "|")]
    [TestCase(IrBinaryOperator.BitwiseXor, IrTypeKind.Integer, "^")]
    [TestCase(IrBinaryOperator.AndAlso, IrTypeKind.Boolean, "&&")]
    [TestCase(IrBinaryOperator.OrElse, IrTypeKind.Boolean, "||")]
    [TestCase(IrBinaryOperator.Equal, IrTypeKind.Integer, "==")]
    [TestCase(IrBinaryOperator.NotEqual, IrTypeKind.Integer, "!=")]
    [TestCase(IrBinaryOperator.LessThan, IrTypeKind.Integer, "<")]
    [TestCase(IrBinaryOperator.LessThanOrEqual, IrTypeKind.Integer, "<=")]
    [TestCase(IrBinaryOperator.GreaterThan, IrTypeKind.Integer, ">")]
    [TestCase(IrBinaryOperator.GreaterThanOrEqual, IrTypeKind.Integer, ">=")]
    [TestCase(IrBinaryOperator.StringConcat, IrTypeKind.String, "++")]
    [TestCase(IrBinaryOperator.StringEquals, IrTypeKind.String, "string==")]
    public void BinaryOperatorMetadataPreservesTypesKeysAndTokens(
        IrBinaryOperator @operator,
        IrTypeKind operandKind,
        string token)
    {
        System.ArgumentNullException.ThrowIfNull(token);
        var factory = new IrFactory();
        var type = operandKind switch
        {
            IrTypeKind.Boolean => factory.BooleanType,
            IrTypeKind.Integer => factory.IntegerType,
            IrTypeKind.String => factory.StringType,
            _ => throw new AssertionException("Unexpected test operand kind.")
        };
        var left = factory.Variable(factory.CreateVariable("left", type));
        var right = factory.Variable(factory.CreateVariable("right", type));

        var first = factory.Binary(@operator, left, right);
        var second = factory.Binary(@operator, left, right);

        Assert.That(second, Is.SameAs(first));
        Assert.That(
            new IrPrinter(factory).Print(first),
            Is.EqualTo("(v0 " + token + " v1)"));
    }

    [Test]
    public void BinaryOperatorKeysAreDistinctWithinEachTypedDomain()
    {
        var factory = new IrFactory();
        var integers = ImmutableArray.Create<IrTerm>(
            factory.Variable(factory.CreateVariable("left", factory.IntegerType)),
            factory.Variable(factory.CreateVariable("right", factory.IntegerType))
        );
        var booleans = ImmutableArray.Create<IrTerm>(
            factory.Variable(factory.CreateVariable("first", factory.BooleanType)),
            factory.Variable(factory.CreateVariable("second", factory.BooleanType))
        );

        AssertDistinct(
            [IrBinaryOperator.Add, IrBinaryOperator.Subtract,
                IrBinaryOperator.Multiply, IrBinaryOperator.Divide,
                IrBinaryOperator.Remainder, IrBinaryOperator.BitwiseAnd,
                IrBinaryOperator.ShiftLeft, IrBinaryOperator.ShiftRight,
                IrBinaryOperator.BitwiseOr, IrBinaryOperator.BitwiseXor],
            integers);
        AssertDistinct(
            [IrBinaryOperator.Equal, IrBinaryOperator.NotEqual,
                IrBinaryOperator.LessThan, IrBinaryOperator.LessThanOrEqual,
                IrBinaryOperator.GreaterThan, IrBinaryOperator.GreaterThanOrEqual],
            integers);
        AssertDistinct(
            [IrBinaryOperator.AndAlso, IrBinaryOperator.OrElse],
            booleans);

        void AssertDistinct(
            ImmutableArray<IrBinaryOperator> operators,
            ImmutableArray<IrTerm> operands)
        {
            if (operands.IsDefault)
            { throw new ArgumentException("Array must be initialized.", nameof(operands)); }
            if (operators.IsDefault)
            { throw new ArgumentException("Array must be initialized.", nameof(operators)); }
            var terms = operators
                .Select(value => factory.Binary(value, operands[0], operands[1]))
                .Cast<IrBinaryTerm>()
                .ToImmutableArray();
            Assert.That(terms, Is.Unique);
            Assert.That(
                terms.Select(static term => term.Operator),
                Is.EqualTo(operators));
        }
    }

    [Test]
    public void InterpreterPreservesShortCircuitEvaluation()
    {
        var factory = new IrFactory();
        var enabled =
            factory.CreateVariable("enabled", factory.BooleanType);
        var divisor =
            factory.CreateVariable("divisor", factory.IntegerType);
        var positiveQuotient = factory.Binary(
            IrBinaryOperator.GreaterThan,
            factory.Binary(
                IrBinaryOperator.Divide,
                factory.Integer(10),
                factory.Variable(divisor)),
            factory.Integer(0));
        var term = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Variable(enabled),
            positiveQuotient);
        var interpreter = new IrInterpreter(factory);

        var skipped = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(enabled, factory.CreateBooleanValue(false)).SetItem(divisor, factory.CreateIntegerValue(0)));
        var evaluated = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(enabled, factory.CreateBooleanValue(true)).SetItem(divisor, factory.CreateIntegerValue(2)));

        Assert.That(skipped.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(skipped.Value!.Boolean, Is.False);
        Assert.That(evaluated.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(evaluated.Value!.Boolean, Is.True);
    }

    [Test]
    public void InterpreterDefinesDivisionAndClassifiesEnvironmentFailures()
    {
        var factory = new IrFactory();
        var dividend =
            factory.CreateVariable("dividend", factory.IntegerType);
        var divisor =
            factory.CreateVariable("divisor", factory.IntegerType);
        var division = factory.Binary(
            IrBinaryOperator.Divide,
            factory.Variable(dividend),
            factory.Variable(divisor));
        var interpreter = new IrInterpreter(factory);

        var divideByZero = interpreter.Evaluate(
            division,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(dividend, factory.CreateIntegerValue(1)).SetItem(divisor, factory.CreateIntegerValue(0)));
        var overflow = interpreter.Evaluate(
            division,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(dividend, factory.CreateIntegerValue(int.MinValue)).SetItem(divisor, factory.CreateIntegerValue(-1)));
        var remainder = interpreter.Evaluate(
            factory.Binary(
                IrBinaryOperator.Remainder,
                factory.Variable(dividend),
                factory.Variable(divisor)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(dividend, factory.CreateIntegerValue(int.MinValue)).SetItem(divisor, factory.CreateIntegerValue(-1)));
        var missing = interpreter.Evaluate(
            division,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(dividend, factory.CreateIntegerValue(1)));
        var invalid = interpreter.Evaluate(
            factory.Variable(dividend),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(dividend, factory.CreateBooleanValue(true)));

        // Division is total: faults are separate guarded terms.
        Assert.That(divideByZero.Value!.Integer, Is.EqualTo(-1));
        Assert.That(overflow.Value!.Integer, Is.EqualTo(int.MinValue));
        Assert.That(remainder.Value!.Integer, Is.Zero);
        Assert.That(
            missing.Unsupported!.Reason,
            Is.EqualTo(IrUnsupportedReason.MissingVariable));
        Assert.That(
            invalid.Unsupported!.Reason,
            Is.EqualTo(IrUnsupportedReason.InvalidVariableValue));
    }

    [TestCase(IrBinaryOperator.Add, "Integer arithmetic requires integer values.")]
    [TestCase(IrBinaryOperator.LessThan, "Integer comparison requires integer values.")]
    [TestCase(IrBinaryOperator.LessThanOrEqual, "Integer comparison requires integer values.")]
    [TestCase(IrBinaryOperator.GreaterThan, "Integer comparison requires integer values.")]
    [TestCase(IrBinaryOperator.GreaterThanOrEqual, "Integer comparison requires integer values.")]
    public void InterpreterRejectsNonIntegerRuntimeKindsForIntegerBinaryOperators(
        IrBinaryOperator @operator, string expectedDetail)
    {
        System.ArgumentNullException.ThrowIfNull(expectedDetail);
        var factory = new IrFactory();
        var left = factory.CreateVariable("left", factory.IntegerType);
        var right = factory.CreateVariable("right", factory.IntegerType);
        var term = factory.Binary(
            @operator,
            factory.Variable(left),
            factory.Variable(right));
        var wrongKind = new IrValue(
            factory.IntegerType,
            IrValueKind.Boolean,
            true);

        var result = new IrInterpreter(factory).Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(left, wrongKind).SetItem(right, factory.CreateIntegerValue(1)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                result.Status,
                Is.EqualTo(IrEvaluationStatus.Unsupported));
            Assert.That(
                result.Unsupported!.Reason,
                Is.EqualTo(IrUnsupportedReason.InvalidVariableValue));
            Assert.That(result.Unsupported.Detail, Is.EqualTo(expectedDetail));
        }
    }

    [Test]
    public void InterpreterDefaultsInvalidSequenceAccess()
    {
        var factory = new IrFactory();
        var sequenceType =
            factory.GetOrCreateSequenceType(factory.IntegerType);
        var sequence =
            factory.CreateVariable("values", sequenceType);
        var index =
            factory.CreateVariable("index", factory.IntegerType);
        var access = factory.SequenceAccess(
            factory.Variable(sequence),
            factory.Variable(index));
        var interpreter = new IrInterpreter(factory);
        var values = factory.CreateSequenceValue(
            sequenceType,
            [factory.CreateIntegerValue(4), factory.CreateIntegerValue(8)]);

        var found = interpreter.Evaluate(
            access,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(sequence, values).SetItem(index, factory.CreateIntegerValue(1)));
        var outside = interpreter.Evaluate(
            access,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(sequence, values).SetItem(index, factory.CreateIntegerValue(2)));
        var nullAccess = interpreter.Evaluate(
            access,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(sequence, factory.CreateNullValue(sequenceType)).SetItem(index, factory.CreateIntegerValue(0)));
        var failingIndex = interpreter.Evaluate(
            factory.SequenceAccess(
                factory.Null(sequenceType),
                factory.Binary(
                    IrBinaryOperator.Divide,
                    factory.Integer(1),
                    factory.Integer(0))));
        var length = interpreter.Evaluate(
            factory.Length(factory.Variable(sequence)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(sequence, values));

        // Term access is total: an invalid access reads the element default.
        Assert.That(found.Value!.Integer, Is.EqualTo(8));
        Assert.That(outside.Value!.Integer, Is.Zero);
        Assert.That(nullAccess.Value!.Integer, Is.Zero);
        Assert.That(failingIndex.Value!.Integer, Is.Zero);
        Assert.That(length.Value!.Integer, Is.EqualTo(2));
    }

    [Test]
    public void InterpreterKeepsReferencesAcrossClassCasts()
    {
        var factory = new IrFactory();
        var sourceType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Source");
        var targetType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Target");
        var source = factory.CreateVariable("source", sourceType);
        var cast = factory.Cast(
            targetType,
            factory.Variable(source));
        var interpreter = new IrInterpreter(factory);

        var unsupported = interpreter.Evaluate(
            cast,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(source, factory.CreateReferenceValue(
                    sourceType,
                    new object())));
        var nullCast = interpreter.Evaluate(
            factory.Cast(targetType, factory.Null(sourceType)));

        // A class cast keeps the reference; its type test is a separate guard.
        Assert.That(unsupported.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(unsupported.Value!.Type, Is.EqualTo(targetType));
        Assert.That(nullCast.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(nullCast.Value!.Kind, Is.EqualTo(IrValueKind.Null));
        Assert.That(nullCast.Value.Type, Is.EqualTo(targetType));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InterpreterDoesNotInventIdentityForComputedStrings(bool wrapConditional)
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        IrTerm Computed()
        {
            return factory.Binary(IrBinaryOperator.StringConcat,
                factory.Conditional(factory.Variable(flag), factory.String("a"), factory.String("b")),
                factory.String("c"));
        }
        IrTerm Operand()
        {
            return wrapConditional
                ? factory.Conditional(factory.Variable(flag), Computed(), factory.String("d"))
                : Computed();
        }
        var comparison = factory.Binary(IrBinaryOperator.NotEqual,
            factory.Cast(factory.ObjectType, Operand()),
            factory.Cast(factory.ObjectType, Operand()));
        var result = new IrInterpreter(factory).Evaluate(comparison,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(flag, factory.CreateBooleanValue(true)));
        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
    }

    [Test]
    public void DirectStringIdentityDoesNotDependOnReusingAConcatenationTerm()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("input", factory.StringType);
        var interpreter = new IrInterpreter(factory);
        var values = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(input, factory.CreateStringValue("a"));
        var text = factory.Binary(IrBinaryOperator.StringConcat, factory.Variable(input), factory.String("b"));
        var literal = factory.String("ab");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreter.Evaluate(factory.Binary(IrBinaryOperator.Equal, text, text), values).Status,
                Is.EqualTo(IrEvaluationStatus.Unsupported));
            Assert.That(interpreter.Evaluate(factory.Binary(IrBinaryOperator.NotEqual, literal, text), values).Status,
                Is.EqualTo(IrEvaluationStatus.Unsupported));
            Assert.That(interpreter.Evaluate(factory.Binary(IrBinaryOperator.StringEquals, text, literal), values).Value!.Boolean, Is.True);
            Assert.That(interpreter.Evaluate(factory.Binary(IrBinaryOperator.NotEqual, text, factory.String("c")), values).Value!.Boolean, Is.True);
            Assert.That(interpreter.Evaluate(factory.Binary(IrBinaryOperator.Equal, text, factory.Null(factory.StringType)), values).Value!.Boolean, Is.False);
        }
    }

    [Test]
    public void ComputedStringIdentityRemainsUnknownAcrossEvaluations()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("input", factory.StringType);
        var interpreter = new IrInterpreter(factory);
        var computed = interpreter.Evaluate(
            factory.Binary(IrBinaryOperator.StringConcat,
                factory.Variable(input), factory.String("suffix")),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(input, factory.CreateStringValue("prefix")));
        Assert.That(computed.Status, Is.EqualTo(IrEvaluationStatus.Value));
        var result = interpreter.Evaluate(factory.Cast(factory.ObjectType, factory.Variable(input)),
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(input, computed.Value!));
        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
    }

    [Test]
    public void SubstitutionDoesNotTurnComputedStringIntoInternedLiteralIdentity()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("input", factory.StringType);
        var computed = factory.Binary(IrBinaryOperator.StringConcat,
            factory.Variable(input), factory.String("suffix"));
        var widened = factory.Cast(factory.ObjectType, computed);
        var rewritten = IrSubstitution.Substitute(factory, widened, input, factory.String("prefix"));
        var interpreter = new IrInterpreter(factory);
        Assert.That(interpreter.Evaluate(widened,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(input, factory.CreateStringValue("prefix")))
            .Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
        Assert.That(interpreter.Evaluate(rewritten).Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
        var folded = factory.Binary(IrBinaryOperator.StringConcat,
            factory.String("prefix"), factory.String("suffix"));
        Assert.That(interpreter.Evaluate(factory.Cast(factory.ObjectType, folded)).Status,
            Is.EqualTo(IrEvaluationStatus.Value));
    }

    [Test]
    public void PrinterBoundsExpandedSharedGraphAndCanBeReused()
    {
        var factory = new IrFactory();
        IrTerm term = factory.Variable(factory.CreateVariable("x", factory.IntegerType));
        var small = factory.Binary(IrBinaryOperator.Add, term, term);
        for (var index = 0; index < 18; index++)
        {
            term = factory.Binary(IrBinaryOperator.Add, term, term);
        }
        var printer = new IrPrinter(factory);
        Assert.Throws<InvalidOperationException>((Action)(() => printer.Print(term)));
        Assert.That(printer.Print(small), Is.EqualTo("(v0 + v0)"));
    }

    [Test]
    public void SuppliedStringIdentitySurvivesObjectRoundTrip()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("input", factory.StringType);
        var supplied = new string('x', 4);
        var widened = factory.Cast(factory.ObjectType, factory.Variable(input));
        var roundTrip = factory.Cast(factory.ObjectType,
            factory.Cast(factory.StringType, widened));
        var result = new IrInterpreter(factory).Evaluate(roundTrip,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(input, factory.CreateStringValue(supplied)));
        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Reference, Is.SameAs(supplied));
    }

    [Test]
    public void InterpreterEvaluatesKnownStringToObjectReferenceCasts()
    {
        var factory = new IrFactory();
        var cast = factory.Cast(
            factory.ObjectType,
            factory.String("sharp"));

        var result = new IrInterpreter(factory).Evaluate(cast);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
            Assert.That(result.Value!.Type, Is.EqualTo(factory.ObjectType));
            Assert.That(result.Value.Kind, Is.EqualTo(IrValueKind.Reference));
            Assert.That(result.Value.Reference, Is.EqualTo("sharp"));
        }
    }

    [Test]
    public void InterpreterUsesConcreteStringReferenceTypeForStringCasts()
    {
        var factory = new IrFactory();
        var source = factory.CreateVariable("source", factory.ObjectType);
        var cast = factory.Cast(
            factory.StringType,
            factory.Variable(source));
        var interpreter = new IrInterpreter(factory);

        var succeeded = interpreter.Evaluate(
            cast,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(source, factory.CreateReferenceValue(
                    factory.ObjectType,
                    "sharp")));
        var failed = interpreter.Evaluate(
            cast,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(source, factory.CreateReferenceValue(
                    factory.ObjectType,
                    new object())));
        var concatNull = interpreter.Evaluate(
            factory.Binary(
                IrBinaryOperator.StringConcat,
                factory.Null(factory.StringType),
                factory.String("proof")));

        Assert.That(succeeded.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(succeeded.Value!.String, Is.EqualTo("sharp"));
        Assert.That(failed.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(failed.Value!.Kind, Is.EqualTo(IrValueKind.Null));
        Assert.That(concatNull.Value!.String, Is.EqualTo("proof"));
    }

    [Test]
    public void InterpreterEvaluatesOperandsBeforeOpaqueAbstention()
    {
        var factory = new IrFactory();
        var receiverType = factory.GetOrCreateReferenceType(
            factory.CreateIdentity(),
            "Box");
        var receiver =
            factory.CreateVariable("box", receiverType);
        var argument =
            factory.CreateVariable("value", factory.IntegerType);
        var instanceMember = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            receiverType,
            "Read",
            factory.IntegerType,
            isStatic: false,
            factory.IntegerType);
        var term = factory.PureOpaque(
            instanceMember,
            factory.Variable(receiver),
            factory.Variable(argument));
        var failingArgumentTerm = factory.PureOpaque(
            instanceMember,
            factory.Null(receiverType),
            factory.Binary(
                IrBinaryOperator.Divide,
                factory.Integer(1),
                factory.Integer(0)));
        var interpreter = new IrInterpreter(factory);

        var failingArgument = interpreter.Evaluate(failingArgumentTerm);
        var nullReceiver = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(receiver, factory.CreateNullValue(receiverType)).SetItem(argument, factory.CreateIntegerValue(1)));
        var missingArgument = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(receiver, factory.CreateReferenceValue(
                    receiverType,
                    new object())));
        var opaque = interpreter.Evaluate(
            term,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(receiver, factory.CreateReferenceValue(
                    receiverType,
                    new object())).SetItem(argument, factory.CreateIntegerValue(1)));

        Assert.That(
            failingArgument.Exception!.Kind,
            Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(
            nullReceiver.Exception!.Kind,
            Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(
            missingArgument.Unsupported!.Reason,
            Is.EqualTo(IrUnsupportedReason.MissingVariable));
        Assert.That(
            opaque.Unsupported!.Reason,
            Is.EqualTo(IrUnsupportedReason.OpaqueTerm));
    }

    private static IrTerm CreatePrintableTerm(
        IrFactory factory,
        string flagName,
        string textName)
    {
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(flagName);
        System.ArgumentNullException.ThrowIfNull(textName);
        var flag = factory.CreateVariable(flagName, factory.BooleanType);
        var text = factory.CreateVariable(textName, factory.StringType);
        return factory.Conditional(
            factory.Variable(flag),
            factory.Binary(
                IrBinaryOperator.StringConcat,
                factory.String("line\n\"x\""),
                factory.Variable(text)),
            factory.String("fallback"));
    }

    private static IrTerm BuildAdditionChain(
        IrFactory factory,
        IrTerm seed,
        IrTerm operand,
        int depth)
    {
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(operand);
        System.ArgumentNullException.ThrowIfNull(seed);
        var term = seed;
        for (var index = 0; index < depth; index++)
        {
            term = factory.Binary(
                IrBinaryOperator.Add,
                term,
                operand);
        }
        return term;
    }

    [Test]
    public void MemoizedSubtermsCannotBypassTheEvaluationDepthLimit()
    {
        const int maximumDepth = 256;
        var factory = new IrFactory();
        var sharedVariable = factory.CreateVariable(
            "shared",
            factory.IntegerType);
        var uncachedVariable = factory.CreateVariable(
            "uncached",
            factory.IntegerType);
        var shared = (IrTerm)factory.Variable(sharedVariable);
        var uncached = (IrTerm)factory.Variable(uncachedVariable);

        var cachedLeafTerm = Nest(shared);
        var uncachedLeafTerm = Nest(uncached);
        var environment = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(sharedVariable, factory.CreateIntegerValue(1)).SetItem(uncachedVariable, factory.CreateIntegerValue(1));
        var interpreter = new IrInterpreter(factory);

        var cachedLeaf = interpreter.Evaluate(cachedLeafTerm, environment);
        var uncachedLeaf = interpreter.Evaluate(uncachedLeafTerm, environment);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                cachedLeaf.Status,
                Is.EqualTo(IrEvaluationStatus.Unsupported),
                "a cached leaf cannot bypass the structural depth limit");
            Assert.That(
                uncachedLeaf.Status,
                Is.EqualTo(IrEvaluationStatus.Unsupported),
                "the equivalent uncached leaf is rejected at the same depth");
        }

        IrTerm Nest(IrTerm leaf)
        {
            System.ArgumentNullException.ThrowIfNull(leaf);
            var term = leaf;
            for (var index = 0; index < maximumDepth; index++)
            {
                term = factory.Binary(
                    IrBinaryOperator.Add,
                    shared,
                    term);
            }
            return term;
        }
    }

    [Test]
    public void DeeplyNestedTermsAbstainInsteadOfExhaustingTheStack()
    {
        var factory = new IrFactory();
        var value = factory.CreateVariable("value", factory.IntegerType);

        // A variable operand keeps the factory from constant-folding the chain
        // away, so the term really is 512 levels deep.
        var variableTerm = (IrTerm)factory.Variable(value);
        var term = BuildAdditionChain(
            factory,
            variableTerm,
            variableTerm,
            512);

        var environment = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(value, factory.CreateIntegerValue(1));
        var result = new IrInterpreter(factory).Evaluate(term, environment);

        // StackOverflowException is uncatchable, so the interpreter has to
        // refuse the term rather than try to evaluate it.
        Assert.That(
            result.Status,
            Is.EqualTo(IrEvaluationStatus.Unsupported));
        Assert.That(
            result.Unsupported!.Reason,
            Is.EqualTo(IrUnsupportedReason.UnsupportedOperation));
    }

    [Test]
    public void TermsWithinTheDepthBudgetStillEvaluate()
    {
        var factory = new IrFactory();
        var value = factory.CreateVariable("value", factory.IntegerType);
        var variableTerm = (IrTerm)factory.Variable(value);
        var term = BuildAdditionChain(
            factory,
            variableTerm,
            variableTerm,
            32);

        var environment = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(value, factory.CreateIntegerValue(1));
        var result = new IrInterpreter(factory).Evaluate(term, environment);

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Integer, Is.EqualTo(33L));
    }

    private sealed class RepeatedReplacementMap : IReadOnlyDictionary<IrVarId, IrTerm>
    {
        private readonly ImmutableDictionary<IrVarId, IrTerm> _values;

        public RepeatedReplacementMap(IrVarId variable, IrTerm replacement)
        {
            ArgumentNullException.ThrowIfNull(replacement);
            if (variable.IsDefault)
            {
                throw new ArgumentException("Variable must be initialized.", nameof(variable));
            }
            _values = ImmutableDictionary<IrVarId, IrTerm>.Empty.Add(variable, replacement);
        }

        public int Count => 2;
        public IEnumerable<IrVarId> Keys => _values.Keys.Concat(_values.Keys);
        public IEnumerable<IrTerm> Values => _values.Values.Concat(_values.Values);
        public IrTerm this[IrVarId /* SPINT001: all values valid - absent keys retain dictionary lookup behavior */ key] => _values[key];
        public bool ContainsKey(IrVarId /* SPINT001: all values valid - absent keys return false */ key)
        {
            return _values.ContainsKey(key);
        }
        public bool TryGetValue(IrVarId /* SPINT001: all values valid - absent keys return false */ key, out IrTerm value)
        {
            return _values.TryGetValue(key, out value!);
        }
        public IEnumerator<KeyValuePair<IrVarId, IrTerm>> GetEnumerator()
        {
            return _values.Concat(_values).GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    private sealed class ChangingIrTermList : IReadOnlyList<IrTerm>
    {
        private readonly IrTerm _first;
        private readonly IrTerm _later;

        public ChangingIrTermList(IrTerm first, IrTerm later)
        {
            System.ArgumentNullException.ThrowIfNull(first);
            System.ArgumentNullException.ThrowIfNull(later);
            _first = first;
            _later = later;
        }

        public int EnumerationCount { get; private set; }

        public int Count => 1;

        public IrTerm this[int index] => index == 0
            ? EnumerationCount <= 1 ? _first : _later
            : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<IrTerm> GetEnumerator()
        {
            EnumerationCount++;
            return ImmutableArray.Create(
                EnumerationCount == 1 ? _first : _later
            ).AsEnumerable().GetEnumerator();
        }

        System.Collections.IEnumerator
            System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
