using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrStringConcatEvaluationTests
{
    [Test]
    public void EachEvaluationIsItsOwnTermWithTheSharedContent()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("s", factory.StringType);
        var s = factory.Variable(variable);
        var first = (IrBinaryTerm)factory.StringConcatEvaluation(s, s);
        var second = (IrBinaryTerm)factory.StringConcatEvaluation(s, s);
        var nested = (IrBinaryTerm)factory.StringConcatEvaluation(first, second);

        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(second.Content, Is.SameAs(first.Content));
        Assert.That(first.Content, Is.SameAs(factory.RewriteBinary(IrBinaryOperator.StringConcat, s, s)));
        Assert.That(nested.Content, Is.SameAs(factory.RewriteBinary(IrBinaryOperator.StringConcat, first.Content!, first.Content!)));
        Assert.That(factory.StringConcatEvaluation(s, s, first.Allocation), Is.SameAs(first));

        var replaced = (IrBinaryTerm)IrSubstitution.Substitute(factory, first, variable, factory.String("a"));

        Assert.That(replaced.Allocation, Is.EqualTo(first.Allocation));
    }

    [Test]
    public void FreshEvaluationDoesNotCollideWithPriorExplicitAllocation()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("s", factory.StringType);
        var s = factory.Variable(variable);
        var explicitEvaluation = (IrBinaryTerm)factory.StringConcatEvaluation(s, s, allocation: 1);
        var markAfterExplicit = factory.Mark();
        var freshEvaluation = (IrBinaryTerm)factory.StringConcatEvaluation(s, s);

        Assert.That(explicitEvaluation.Allocation, Is.EqualTo(1));
        Assert.That(markAfterExplicit.Evaluations, Is.GreaterThanOrEqualTo(1));
        Assert.That(freshEvaluation, Is.Not.SameAs(explicitEvaluation));
        Assert.That(freshEvaluation.Allocation, Is.GreaterThan(explicitEvaluation.Allocation));
        Assert.That(factory.StringConcatEvaluation(s, s, explicitEvaluation.Allocation), Is.SameAs(explicitEvaluation));
    }

    [Test]
    public void CrossFactorySubstitutionAdvancesTargetEvaluationCounter()
    {
        var source = new IrFactory();
        var sourceVar = source.CreateVariable("s", source.StringType);
        var sourceS = source.Variable(sourceVar);
        _ = source.StringConcatEvaluation(sourceS, sourceS);
        var second = (IrBinaryTerm)source.StringConcatEvaluation(sourceS, sourceS);

        var target = new IrFactory();
        var targetVar = target.CreateVariable("t", target.StringType);
        var targetT = target.Variable(targetVar);
        var copied = (IrBinaryTerm)target.StringConcatEvaluation(targetT, targetT, second.Allocation);
        var fresh = (IrBinaryTerm)target.StringConcatEvaluation(targetT, targetT);

        Assert.That(copied.Allocation, Is.EqualTo(second.Allocation));
        Assert.That(fresh, Is.Not.SameAs(copied));
        Assert.That(fresh.Allocation, Is.GreaterThan(copied.Allocation));
        Assert.That(target.StringConcatEvaluation(targetT, targetT, copied.Allocation), Is.SameAs(copied));
    }
}
