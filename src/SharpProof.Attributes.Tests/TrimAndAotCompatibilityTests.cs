using System.Reflection;
using NUnit.Framework;
using SharpProof.Attributes;

namespace SharpProof.Attributes.Test;

[TestFixture]
internal sealed class TrimAndAotCompatibilityTests
{
    [Test]
    public void AttributesAssemblyDeclaresTrimAndAotCompatibilityMetadata()
    {
        var metadata = typeof(Contract)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(static attribute => attribute.Key, static attribute => attribute.Value, StringComparer.Ordinal);

        var targetFramework = typeof(Contract)
            .Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()
            ?.FrameworkName;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                metadata.TryGetValue("IsTrimmable", out var isTrimmable),
                Is.True,
                "SharpProof.Attributes must declare AssemblyMetadata(IsTrimmable, True)."
            );
            Assert.That(isTrimmable, Is.EqualTo("True"));
            Assert.That(
                targetFramework,
                Is.EqualTo(".NETCoreApp,Version=v8.0"),
                "Modern .NET consumers must resolve the trim/AOT-compatible net8.0 SharpProof.Attributes target."
            );
        }
    }

    [Test]
    public void TrimAndAotSafeAttributeValidationAcceptsValidInputsAndRejectsInvalidOnes()
    {
        var effect = new EffectContractAttribute(SharpProofEffect.Allocates | SharpProofEffect.Throws);
        var capabilities = new AllowedCapabilitiesAttribute(SharpProofCapability.IO | SharpProofCapability.Clock);
        var exceptions = new AllowedExceptionsAttribute(typeof(InvalidOperationException));
        var bound = new ResourceUpperBoundAttribute(ResourceMetric.LoopBodyEntries, 4, "count", 2);
        var runtimeBound = new ResourceTaskRuntimeUpperBoundAttribute(
            ResourceTaskRuntimeQuantity.TotalFaultEpisodesPerInvocation,
            1,
            "reviewed-manifest"
        );
        var deployment = new ResourceTaskDeploymentAttribute(
            ResourceTaskDeploymentProfile.CoreClr8032LinuxX64OrdinaryJitStockClosed,
            new string('a', 64),
            "reviewed-deployment"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(effect.Effects, Is.EqualTo(SharpProofEffect.Allocates | SharpProofEffect.Throws));
            Assert.That(capabilities.Capabilities, Is.EqualTo(SharpProofCapability.IO | SharpProofCapability.Clock));
            Assert.That(exceptions.ExceptionTypes, Is.EqualTo(new[] { typeof(InvalidOperationException) }));
            Assert.That(bound.Metric, Is.EqualTo(ResourceMetric.LoopBodyEntries));
            Assert.That(runtimeBound.Quantity, Is.EqualTo(ResourceTaskRuntimeQuantity.TotalFaultEpisodesPerInvocation));
            Assert.That(deployment.DeploymentManifestSha256, Is.EqualTo(new string('a', 64)));

            Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _ = new EffectContractAttribute((SharpProofEffect)(1L << 60))));
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => _ = new AllowedCapabilitiesAttribute((SharpProofCapability)(1 << 30)))
            );
            Assert.Throws<ArgumentNullException>((Action)(() => _ = new AllowedExceptionsAttribute(null!)));
            Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _ = new ResourceUpperBoundAttribute((ResourceMetric)999, 1)));
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => _ = new ResourceUpperBoundAttribute(ResourceMetric.LoopBodyEntries, -1))
            );
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => _ = new ResourceUpperBoundAttribute(ResourceMetric.LoopBodyEntries, 0, "n", -1))
            );
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => _ = new ResourceTaskRuntimeUpperBoundAttribute((ResourceTaskRuntimeQuantity)999, 1, "e"))
            );
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(
                    () =>
                        _ = new ResourceTaskRuntimeUpperBoundAttribute(ResourceTaskRuntimeQuantity.TotalFaultEpisodesPerInvocation, -1, "e")
                )
            );
            Assert.Throws<ArgumentNullException>(
                (Action)(
                    () =>
                        _ = new ResourceTaskDeploymentAttribute(
                            ResourceTaskDeploymentProfile.CoreClr8032LinuxX64OrdinaryJitStockClosed,
                            null!,
                            "e"
                        )
                )
            );
        }
    }
}
