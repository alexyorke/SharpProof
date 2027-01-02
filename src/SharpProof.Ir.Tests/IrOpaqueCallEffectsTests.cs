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

    [TestCase((int)IrOpaqueCallEffects.None, 0L)]
    [TestCase((int)IrOpaqueCallEffects.ReadsAmbient, 1L << 4)]
    [TestCase((int)IrOpaqueCallEffects.Reads, IrOpaqueCallSite.AnyStateReadsMask)]
    [TestCase((int)IrOpaqueCallEffects.Writes, IrOpaqueCallSite.AnyStateWritesMask)]
    [TestCase((int)IrOpaqueCallEffects.Allocates, 1L << 10)]
    [TestCase((int)IrOpaqueCallEffects.Throws, 1L << 11)]
    [TestCase((int)IrOpaqueCallEffects.Synchronizes, 1L << 12)]
    [TestCase((int)IrOpaqueCallEffects.InputOutput, (1L << 4) | (1L << 9))]
    [TestCase((int)IrOpaqueCallEffects.Nondeterminism, 1L << 13)]
    [TestCase((int)IrOpaqueCallEffects.NativeCode, 1L << 14)]
    [TestCase((int)IrOpaqueCallEffects.Reflection, 1L << 15)]
    [TestCase((int)IrOpaqueCallEffects.All, IrOpaqueCallSite.AllEffectsMask)]
    [TestCase((int)(IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient), IrOpaqueCallSite.AllEffectsMask)]
    public void ProjectEffectBitsMapsAllIrEffectFlags(int effects, long expected)
    {
        Assert.That(IrOpaqueCallSite.ProjectEffectBits((IrOpaqueCallEffects)effects), Is.EqualTo(expected));
    }

    [TestCase((int)IrOpaqueCallEffects.None, 0)]
    [TestCase((int)IrOpaqueCallEffects.ReadsAmbient, 0)]
    [TestCase((int)IrOpaqueCallEffects.InputOutput, 1 << 0)]
    [TestCase((int)IrOpaqueCallEffects.Nondeterminism, 1 << 9)]
    [TestCase((int)IrOpaqueCallEffects.Reflection, 1 << 10)]
    [TestCase((int)IrOpaqueCallEffects.Synchronizes, 1 << 11)]
    [TestCase((int)IrOpaqueCallEffects.NativeCode, 1 << 12)]
    [TestCase((int)IrOpaqueCallEffects.All, 0x1FFF)]
    [TestCase((int)(IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient), 0x1FFF)]
    public void ProjectCapabilityBitsMapsAllIrEffectFlags(int effects, int expected)
    {
        Assert.That(IrOpaqueCallSite.ProjectCapabilityBits((IrOpaqueCallEffects)effects), Is.EqualTo(expected));
    }

    [Test]
    public void ProjectCapabilityBitsPrefersDeclaredCapabilities()
    {
        var effects = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.InputOutput, 1 << 6);

        Assert.That(IrOpaqueCallSite.ProjectCapabilityBits(effects), Is.EqualTo(1 << 6));
    }
}
