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

        // A substitution keeps the evaluation.
        var replaced = (IrBinaryTerm)IrSubstitution.Substitute(factory, first, variable, factory.String("a"));

        Assert.That(replaced.Allocation, Is.EqualTo(first.Allocation));
    }
}
