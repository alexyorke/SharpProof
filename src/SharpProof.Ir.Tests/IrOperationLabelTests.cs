using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrOperationLabelTests
{
    // A label kept as parts reads as the text the parts join to.
    [Test]
    public void LabelsReadAsTheTextOfTheirParts()
    {
        var factory = new IrFactory();
        var span = new IrSourceSpan("a.cs", 7, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(factory, factory.CreateOperation(new IrOperationLabel("Invocation@", 7), span)), Is.EqualTo("Invocation@7"));
            Assert.That(
                Text(factory, factory.CreateOperation(IrOpaqueCallSite.Label(IrOpaqueCallEffects.Throws, "A::M:B"), span)),
                Is.EqualTo(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.Throws, "A::M:B"))
            );
            Assert.That(Text(factory, factory.CreateOperation("text")), Is.EqualTo("text"));
            Assert.That(factory.GetOperationInfo(factory.CreateOperation(" ")).Description, Is.Null);
            Assert.That(factory.GetOperationInfo(factory.CreateOperation()).Description, Is.Null);
        }
    }

    // A decoded program has only the text of a call site, a lowered one its parts. Both answer alike.
    [TestCase(false)]
    [TestCase(true)]
    public void PartsAndTextAnswerTheSameQuestions(bool inductiveRoot)
    {
        var factory = new IrFactory();
        var parts = factory.CreateOperation(
            inductiveRoot ? IrOpaqueCallSite.InductiveRootCall("member") : IrOpaqueCallSite.Label(IrOpaqueCallEffects.All, "member")
        );
        var text = factory.CreateOperation(Text(factory, parts));
        var other = factory.CreateOperation();

        using (Assert.EnterMultipleScope())
        {
            foreach (var site in new[] { parts, text })
            {
                Assert.That(IrOpaqueCallSite.Effects(factory, site), Is.EqualTo(IrOpaqueCallEffects.All));
                Assert.That(IrOpaqueCallSite.IsInductiveRootCall(factory, site), Is.EqualTo(inductiveRoot));
                Assert.That(IrOpaqueCallSite.IsOpaqueCall(factory, site), Is.True);
            }
            Assert.That(IrOpaqueCallSite.IsOpaqueCall(factory, other), Is.False);
            Assert.That(factory.GetOperationInfo(parts).Description, Is.EqualTo(factory.GetOperationInfo(text).Description));
        }
    }

    // A prefix is compared with the whole text, wherever the head ends.
    [TestCase("At@", true)]
    [TestCase("At@1", true)]
    [TestCase("At@12:mem", true)]
    [TestCase("At@2", false)]
    [TestCase("Attribute@", false)]
    [TestCase("", true)]
    public void APrefixMayReachPastTheHead(string prefix, bool expected)
    {
        Assert.That(new IrOperationLabel("At@", 12, "member").StartsWith(prefix), Is.EqualTo(expected));
        Assert.That(new IrOperationLabel("At@12:member").StartsWith(prefix), Is.EqualTo(expected));
        Assert.That(new IrOperationLabel(null).StartsWith(prefix), Is.EqualTo(prefix?.Length == 0));
    }

    private static string? Text(IrFactory factory, OperationId operation)
    {
        return factory.GetOperationInfo(operation).Description is { } text ? factory.GetString(text) : null;
    }
}
