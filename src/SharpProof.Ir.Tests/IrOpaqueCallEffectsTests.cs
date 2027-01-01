using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class IrOpaqueCallEffectsTests
{
    [Test]
    public void WithCapabilitiesPreservesKnownAndZeroCapabilities()
    {
        var none = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.None, 0);
        var single = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.None, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IrOpaqueCallSite.Capabilities(none), Is.EqualTo(0));
            Assert.That(IrOpaqueCallSite.IsObservablyImpure(none), Is.False);
            Assert.That(IrOpaqueCallSite.Capabilities(single), Is.EqualTo(1));
            Assert.That(IrOpaqueCallSite.IsObservablyImpure(single), Is.True);
        }
    }

    [TestCase(1 << 13)]
    [TestCase(1 << 30)]
    [TestCase(-1)]
    public void WithCapabilitiesFailsClosedWhenUnknownCapabilityBitsAreSet(int capabilities)
    {
        var effects = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.None, capabilities);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IrOpaqueCallSite.IsObservablyImpure(effects), Is.True,
                "Unknown capability bits must not be silently truncated to pure.");
            Assert.That(IrOpaqueCallSite.Capabilities(effects), Is.EqualTo(0x1FFF),
                "Unknown capability bits must fail closed to all declared capability bits.");
            Assert.That(effects & IrOpaqueCallEffects.All, Is.EqualTo(IrOpaqueCallEffects.All),
                "Unknown capability bits must fail closed to all effect flags.");
            Assert.That(effects & IrOpaqueCallEffects.ReadsAmbient, Is.EqualTo(IrOpaqueCallEffects.ReadsAmbient),
                "Unknown capability bits must fail closed to ReadsAmbient.");
        }
    }

    [Test]
    public void WithCapabilitiesRoundTripsThroughOperationLabel()
    {
        var factory = new IrFactory();
        var effects = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.None, 1 << 13);
        var site = factory.CreateOperation(IrOpaqueCallSite.Label(effects, "UnknownCap.Call"));

        var parsed = IrOpaqueCallSite.Effects(factory, site);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed, Is.EqualTo(effects));
            Assert.That(IrOpaqueCallSite.IsObservablyImpure(parsed), Is.True);
            Assert.That(IrOpaqueCallSite.Capabilities(parsed), Is.EqualTo(0x1FFF));
        }
    }

    [Test]
    public void WithCapabilitiesAllAndMaxValuePreservesFullMask()
    {
        var effects = IrOpaqueCallSite.WithCapabilities(
            IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient,
            int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IrOpaqueCallSite.IsObservablyImpure(effects), Is.True);
            Assert.That(IrOpaqueCallSite.Capabilities(effects), Is.EqualTo(0x1FFF));
            Assert.That(effects & IrOpaqueCallEffects.All, Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(effects & IrOpaqueCallEffects.ReadsAmbient, Is.EqualTo(IrOpaqueCallEffects.ReadsAmbient));
        }
    }
}
