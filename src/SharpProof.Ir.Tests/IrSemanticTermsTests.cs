using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrSemanticTermsTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void BooleanCombinationsRejectDefaultAfterFactoryValidation(bool conjunction)
    {
        var factory = new IrFactory();
        Func<IrFactory, System.Collections.Immutable.ImmutableArray<IrTerm>, IrTerm> operation = conjunction ? IrSemanticTerms.Conjoin : IrSemanticTerms.Disjoin;
        var missingFactory = Assert.Throws<ArgumentNullException>((Action)(() => operation(null!, default)));
        Assert.That(missingFactory!.ParamName, Is.EqualTo("factory"));
        var missingTerms = Assert.Throws<ArgumentNullException>((Action)(() => operation(factory, default)));
        Assert.That(missingTerms!.ParamName, Is.EqualTo("terms"));
        Assert.That(operation(factory, []), Is.SameAs(factory.Boolean(conjunction)));
    }

    [Test]
    public void SingletonBooleanCombinationsRejectInvalidTerms()
    {
        var factory = new IrFactory();
        var foreignFactory = new IrFactory();

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentException>(
                (Action)(() => IrSemanticTerms.Conjoin(
                    factory,
                    [factory.Integer(1)])));
            Assert.Throws<ArgumentException>(
                (Action)(() => IrSemanticTerms.Disjoin(
                    factory,
                    [factory.Integer(1)])));
            Assert.Throws<ArgumentException>(
                (Action)(() => IrSemanticTerms.Conjoin(
                    factory,
                    [foreignFactory.Boolean(true)])));
            Assert.Throws<ArgumentException>(
                (Action)(() => IrSemanticTerms.Disjoin(
                    factory,
                    [foreignFactory.Boolean(false)])));
        }
    }

    [Test]
    public void DepthMemoAndBatchSubstitutionReuseCachedTerms()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("x", factory.IntegerType);
        var leaf = factory.Variable(variable);
        var shared = factory.Binary(IrBinaryOperator.Add, leaf, factory.Integer(1));
        var dag = factory.Binary(IrBinaryOperator.Add, shared, shared);
        var memo = new Dictionary<IrId, int>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IrTermAnalysis.GetDepth(factory.Integer(1), memo), Is.EqualTo(1));
            Assert.That(IrTermAnalysis.GetDepth(dag, memo), Is.EqualTo(3));
            Assert.That(IrTermAnalysis.GetDepth(dag, memo), Is.EqualTo(3));
            var rewritten = IrSubstitution.SubstituteMany(
                factory,
                [dag, dag, factory.Integer(2)],
                new Dictionary<IrVarId, IrTerm> { [variable] = factory.Integer(5) });
            Assert.That(rewritten[0], Is.SameAs(rewritten[1]));
            Assert.That(rewritten[2], Is.SameAs(factory.Integer(2)));
        }
    }
}
