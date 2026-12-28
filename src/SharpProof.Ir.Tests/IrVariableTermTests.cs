using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrVariableTermTests
{
    // Terms are numbered in the order they are first asked for, whatever table finds them again.
    [Test]
    public void AVariableHasOneTermNumberedByItsFirstUse()
    {
        var factory = new IrFactory();
        var first = factory.CreateVariable("first", factory.IntegerType);
        var second = factory.CreateVariable("second", factory.BooleanType);
        var later = factory.Variable(second);
        var constant = factory.Integer(7);
        var earlier = factory.Variable(first);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Variable(second), Is.SameAs(later));
            Assert.That(factory.Variable(first), Is.SameAs(earlier));
            Assert.That(constant.Id.Value, Is.EqualTo(later.Id.Value + 1));
            Assert.That(earlier.Id.Value, Is.EqualTo(later.Id.Value + 2));
            Assert.That((later.Variable, later.Type), Is.EqualTo((second, factory.BooleanType)));
            Assert.That(factory.GetTerm(later.Id), Is.SameAs(later));
        }
    }
}
