using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A kept translation is copied with the new frame's variables in place of those
// of the frame it was made for.
[TestFixture]
public sealed class CalleeCopyTests
{
    [Test]
    public void AnOlderTermIsRewrittenForTheNewFrame()
    {
        var factory = new IrFactory();
        var first = factory.CreateVariable("first", factory.IntegerType);
        // Made before the translation, which never asks for the variable's own term.
        var older = factory.Binary(IrBinaryOperator.Add, factory.Variable(first), factory.Integer(1));
        var kept = Returning(factory, older, first);
        var second = factory.CreateVariable("second", factory.IntegerType);

        var copy = CalleeCopy.Create(factory, kept, [second]);

        Assert.That(copy!.Term(older),
            Is.SameAs(factory.Binary(IrBinaryOperator.Add, factory.Variable(second), factory.Integer(1))));
    }

    [Test]
    public void AProgramNamingAFrameVariableWithNoCounterpartIsNotCopied()
    {
        var factory = new IrFactory();
        var bound = factory.CreateVariable("bound", factory.IntegerType);
        var unbound = factory.CreateVariable("unbound", factory.IntegerType);
        var kept = Returning(factory, factory.Variable(unbound), bound);

        var copy = CalleeCopy.Create(factory, kept, [factory.CreateVariable("second", factory.IntegerType)]);

        Assert.That(copy, Is.Null);
    }

    // A translation of one return of the value, for a frame whose only binding is given.
    private static CalleeTranslation Returning(IrFactory factory, IrTerm value, IrVarId binding)
    {
        var start = factory.Mark();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        builder.Return(entry, factory.CreateOperation("return"), value);
        var result = new FrontendProgramLoweringResult(builder.Build(), default, [], [], []);
        return new(null!, result, [binding], binding.Value, start, factory.Mark(), default, [], 1);
    }
}
