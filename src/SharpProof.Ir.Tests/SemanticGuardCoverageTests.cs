using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class SemanticGuardCoverageTests
{
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, true, true)]
    public void GuardAppliesTheConsequenceOnlyWhenItsConditionHolds(bool conditionValue, bool consequenceValue, bool expected)
    {
        var factory = new IrFactory();
        var condition = factory.CreateVariable("condition", factory.BooleanType);
        var consequence = factory.CreateVariable("consequence", factory.BooleanType);
        var term = IrSemanticTerms.Guard(factory, factory.Variable(condition), factory.Variable(consequence));
        var result = new IrInterpreter(factory).Evaluate(
            term,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                    condition,
                    factory.CreateBooleanValue(conditionValue)
                )
                .SetItem(consequence, factory.CreateBooleanValue(consequenceValue))
        );

        Assert.That(result.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(result.Value!.Boolean, Is.EqualTo(expected));
        Assert.That(IrTermAnalysis.CollectVariables(term), Is.EquivalentTo(ImmutableArray.Create(condition, consequence)));
    }

    [TestCase("factory")]
    [TestCase("condition")]
    [TestCase("consequence")]
    public void GuardNamesItsMissingRequiredArgument(string missing)
    {
        System.ArgumentNullException.ThrowIfNull(missing);

        var factory = new IrFactory();

        var error = Assert.Throws<ArgumentNullException>(
            (Action)(
                () =>
                    IrSemanticTerms.Guard(
                        missing == "factory" ? null! : factory,
                        missing == "condition" ? null! : factory.Boolean(true),
                        missing == "consequence" ? null! : factory.Boolean(false)
                    )
            )
        );

        Assert.That(error!.ParamName, Is.EqualTo(missing));
    }

    [Test]
    public void VariableCollectionRequiresAnExpression()
    {
        var error = Assert.Throws<ArgumentNullException>((Action)(() => IrTermAnalysis.CollectVariables(null!)));

        Assert.That(error!.ParamName, Is.EqualTo("root"));
    }

    [TestCase(0, true)]
    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(1, false)]
    [TestCase(7, true)]
    [TestCase(7, false)]
    public void BooleanCombinationsPreserveEmptySingletonAndMultipleConditions(int count, bool firstValue)
    {
        var factory = new IrFactory();
        var terms = ImmutableArray.CreateBuilder<IrTerm>();
        var values = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        var expectedConjunction = true;
        var expectedDisjunction = false;
        for (var index = 0; index < count; index++)
        {
            var variable = factory.CreateVariable("condition" + index, factory.BooleanType);
            var value = index == 0 ? firstValue : index % 2 == 0;
            terms.Add(factory.Variable(variable));
            values.Add(variable, factory.CreateBooleanValue(value));
            expectedConjunction &= value;
            expectedDisjunction |= value;
        }
        var termSnapshot = terms.ToImmutable();
        var valueSnapshot = values.ToImmutable();
        var interpreter = new IrInterpreter(factory);
        var conjunction = interpreter.Evaluate(IrSemanticTerms.Conjoin(factory, termSnapshot), valueSnapshot);
        var disjunction = interpreter.Evaluate(IrSemanticTerms.Disjoin(factory, termSnapshot), valueSnapshot);

        Assert.That(conjunction.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(disjunction.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(conjunction.Value!.Boolean, Is.EqualTo(expectedConjunction));
        Assert.That(disjunction.Value!.Boolean, Is.EqualTo(expectedDisjunction));
    }
}
