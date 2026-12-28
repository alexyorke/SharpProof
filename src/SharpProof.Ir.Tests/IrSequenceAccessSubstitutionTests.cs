using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
internal sealed class IrSequenceAccessSubstitutionTests
{
    // Substituting into a sequence access rebuilds it from its replaced operands, and an access the
    // variable does not occur in comes back as the same term.
    [Test]
    public void SubstitutingIntoASequenceAccessRebuildsItFromTheReplacedOperands()
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var sequence = factory.CreateVariable("sequence", sequenceType);
        var index = factory.CreateVariable("index", factory.IntegerType);
        var access = factory.SequenceAccess(factory.Variable(sequence), factory.Variable(index));
        var other = factory.Variable(factory.CreateVariable("other", sequenceType));

        var replacedIndex = IrSubstitution.Substitute(factory, access, index, factory.Integer(2));

        Assert.That(replacedIndex, Is.SameAs(factory.SequenceAccess(factory.Variable(sequence), factory.Integer(2))));

        var replacedSequence = IrSubstitution.Substitute(factory, access, sequence, other);

        Assert.That(replacedSequence, Is.SameAs(factory.SequenceAccess(other, factory.Variable(index))));

        var unrelated = factory.CreateVariable("unrelated", factory.IntegerType);

        Assert.That(IrSubstitution.Substitute(factory, access, unrelated, factory.Integer(1)), Is.SameAs(access));
    }
}
