using System.Reflection;
using NUnit.Framework;
using SharpProof.Attributes;

namespace SharpProof.Attributes.Test;

[TestFixture]
internal sealed class EquivalentToAttributeTests
{
    [Test]
    public void PreservesDeclaredIdentifier()
    {
        var attribute = new EquivalentToAttribute("refactor-v2");

        Assert.That(attribute.Id, Is.EqualTo("refactor-v2"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\t\r\n")]
    public void RejectsNullEmptyOrWhitespaceIdentifier(string? id)
    {
        var exception = Assert.Throws<ArgumentException>(() => _ = new EquivalentToAttribute(id!));

        Assert.That(exception!.ParamName, Is.EqualTo("id"));
    }

    [Test]
    public void TargetsOnlyMethodsAllowsMultipleAndIsNotInherited()
    {
        var usage = typeof(EquivalentToAttribute).GetCustomAttribute<AttributeUsageAttribute>();

        Assert.That(usage, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(usage!.ValidOn, Is.EqualTo(AttributeTargets.Method));
            Assert.That(usage.AllowMultiple, Is.True);
            Assert.That(usage.Inherited, Is.False);
        }
    }

    [Test]
    public void MultipleEquivalentToAttributesAreDiscoverableOnMethod()
    {
        var method = typeof(EquivalentToAttributeTests).GetMethod(
            nameof(MultiGroupSample),
            BindingFlags.NonPublic | BindingFlags.Static
        );

        Assert.That(method, Is.Not.Null);

        var ids = method!
            .GetCustomAttributes<EquivalentToAttribute>(inherit: false)
            .Select(static attribute => attribute.Id)
            .ToArray();

        Assert.That(ids, Is.EquivalentTo(new[] { "group-a", "group-b" }));
    }

    [EquivalentTo("group-a")]
    [EquivalentTo("group-b")]
    private static int MultiGroupSample(int value)
    {
        return value;
    }
}
