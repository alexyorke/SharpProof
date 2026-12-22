using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrOperationSitesTests
{
    // A portable program carries these texts, so a change here changes every artifact.
    [Test]
    public void EachSiteKeepsTheTextArtifactsCarry()
    {
        ImmutableArray<string> actual =
        [
            IrOperationSites.At("Binary", 7), IrOperationSites.FieldRead(7), IrOperationSites.StaticFieldRead(7), IrOperationSites.StateRead(7),
            IrOperationSites.ImmutableStaticRead(7), IrOperationSites.StructUpdate(7), IrOperationSites.InitializedStatic(7, 2),
            IrOperationSites.Incomplete("Member"), IrOperationSites.ExplicitThrow(["A", "B"], false), IrOperationSites.ExplicitThrow(["A", "B"], true),
            IrWriteSites.Fresh(7), IrWriteSites.LoopCell(7), IrOpaqueCallSite.MemberName("await"),
            IrOpaqueCallSite.Describe(IrOpaqueCallEffects.Throws, IrOpaqueCallSite.BeyondMaximumArrayLength)
        ];
        ImmutableArray<string> expected =
        [
            "Binary@7", "FieldReference@7", "StaticFieldReference@7", "StateReference@7", "ImmutableStaticReference@7", "StructUpdate@7",
            "InitializedStatic@7#2", "candidate:cfg:Member", "explicit-throw:A;B", "explicit-throw:exact:A;B", "FreshWrite@7", "LoopCell@7",
            "opaque-call:await", "opaque-call:1:array:beyond-maximum-length"
        ];
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void OnlyAReadOfStateReadsState()
    {
        var factory = new IrFactory();
        foreach (var text in ImmutableArray.Create(IrOperationSites.FieldRead(1), IrOperationSites.StaticFieldRead(1), IrOperationSites.StateRead(1),
            IrOperationSites.At("PropertyReference", 1), IrOperationSites.At("CompoundAssignment", 1)))
        { Assert.That(IrOperationSites.ReadsState(factory, factory.CreateOperation(text)), Is.True, text); }
        foreach (var text in ImmutableArray.Create(IrOperationSites.ImmutableStaticRead(1), IrOperationSites.At("Binary", 1), IrWriteSites.Fresh(1)))
        { Assert.That(IrOperationSites.ReadsState(factory, factory.CreateOperation(text)), Is.False, text); }
        Assert.That(IrOperationSites.ReadsState(factory, factory.CreateOperation()), Is.False);
        Assert.That(IrOperationSites.ReadsStaticField(factory, factory.CreateOperation(IrOperationSites.StaticFieldRead(1))), Is.True);
        Assert.That(IrOperationSites.ReadsStaticField(factory, factory.CreateOperation(IrOperationSites.FieldRead(1))), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AThrowSiteGivesBackItsTypes(bool exact)
    {
        var factory = new IrFactory();
        var site = factory.CreateOperation(IrOperationSites.ExplicitThrow(["A", "B"], exact));
        Assert.That(IrOperationSites.ThrownTypes(factory, site), Is.EqualTo(ImmutableArray.Create("A", "B")));
        Assert.That(IrOperationSites.IsExactThrow(factory, site), Is.EqualTo(exact));
        Assert.That(IrOperationSites.ThrownTypes(factory, factory.CreateOperation("Throw@1")), Is.Empty);
    }

    [Test]
    public void AnIncompleteSiteAndAnOpaqueCallAreRecognized()
    {
        var factory = new IrFactory();
        var incomplete = factory.CreateOperation(IrOperationSites.Incomplete("Member"));
        var call = factory.CreateOperation(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.None, "Call"));
        Assert.That(IrOperationSites.IncompleteSite(factory, incomplete), Is.EqualTo("Member"));
        Assert.That(IrOperationSites.IncompleteSite(factory, call), Is.Null);
        Assert.That(IrOpaqueCallSite.IsOpaqueCall(factory, call), Is.True);
        Assert.That(IrOpaqueCallSite.IsOpaqueCall(factory, incomplete), Is.False);
    }
}
