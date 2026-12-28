namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class AutoPropertyFactsCoverageTests
{
    [Test]
    public void IsAccessorRejectsNullMethod()
    {
        Assert.Throws<ArgumentNullException>(() => _ = AutoPropertyFacts.IsAccessor(null!, default));
    }

    [Test]
    public void IsAutoPropertyRejectsNullProperty()
    {
        Assert.Throws<ArgumentNullException>(() => _ = AutoPropertyFacts.IsAutoProperty(null!, default));
    }

    [Test]
    public void TryGetBackingFieldRejectsNullProperty()
    {
        Assert.Throws<ArgumentNullException>(() => _ = AutoPropertyFacts.TryGetBackingField(null!, out _));
    }
}
