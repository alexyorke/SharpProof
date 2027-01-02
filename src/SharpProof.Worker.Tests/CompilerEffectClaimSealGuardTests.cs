using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CompilerEffectClaimSealGuardTests
{
    [Test]
    public void SealRejectsNullClaimWithItsParameterName()
    {
        var error = Assert.Throws<ArgumentNullException>(() => CompilerEffectClaimArtifactCodec.Seal(null!));

        Assert.That(error!.ParamName, Is.EqualTo("value"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SealRejectsMissingConstraintDataBeforeReplacingDigest(bool missingConstraint)
    {
        var claim = CreateClaim();
        CompilerEffectClaimArtifactCodec.Seal(claim);
        var originalDigest = claim.EvidenceSha256;
        if (missingConstraint)
        {
            {
                claim = claim with { Constraint = null! };
            }
        }
        else
        {
            {
                claim = claim with { Constraint = claim.Constraint with { AllowedExceptionTypes = default } };
            }
        }

        var error = Assert.Throws<InvalidDataException>(() => CompilerEffectClaimArtifactCodec.Seal(claim));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Is.EqualTo("Compiler effect-claim evidence is invalid."));
            Assert.That(claim.EvidenceSha256, Is.EqualTo(originalDigest));
        }
    }

    [Test]
    public void SealProducesStableDigestForValidExceptionEvidence()
    {
        var claim = CreateClaim();
        CompilerEffectClaimArtifactCodec.Seal(claim);
        var originalDigest = claim.EvidenceSha256;

        Assert.That(WorkerProtocolJson.IsSha256(originalDigest), Is.True);
        Assert.That((Action)(() => CompilerEffectClaimArtifactCodec.Validate(claim)), Throws.Nothing);

        CompilerEffectClaimArtifactCodec.Seal(claim);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.EvidenceSha256, Is.EqualTo(originalDigest));
            Assert.That(claim.Constraint.AllowedExceptionTypes, Has.Length.EqualTo(1));
            Assert.That(claim.Constraint.AllowedExceptionTypes[0], Is.EqualTo("T:System.InvalidOperationException"));
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    [TestCase(nameof(WorkerEffectContractKind.EnforcePure))]
    [TestCase(nameof(WorkerEffectContractKind.DoesNotThrow))]
    [TestCase(nameof(WorkerEffectContractKind.EffectContract))]
    public void ValidateAcceptsSealedNonResourceEffectClaim(string kindName)
    {
        var claim = CreateNonResourceClaim(Enum.Parse<WorkerEffectContractKind>(kindName));
        CompilerEffectClaimArtifactCodec.Seal(claim);

        Assert.That((Action)(() => CompilerEffectClaimArtifactCodec.Validate(claim)), Throws.Nothing);
    }

    [TestCase(nameof(WorkerEffectContractKind.EnforcePure))]
    [TestCase(nameof(WorkerEffectContractKind.DoesNotThrow))]
    [TestCase(nameof(WorkerEffectContractKind.EffectContract))]
    public void ValidateRejectsForgedDigestAndTamperedFieldsForNonResourceEffectClaims(string kindName)
    {
        var kind = Enum.Parse<WorkerEffectContractKind>(kindName);
        var valid = CreateNonResourceClaim(kind);
        CompilerEffectClaimArtifactCodec.Seal(valid);
        var incomplete = valid with
        {
            Reason = WorkerClaimReason.EffectSummaryIncomplete,
            Certainty = WorkerEffectEvidenceCertainty.IncompleteMayEffectSummary,
        };
        CompilerEffectClaimArtifactCodec.Seal(incomplete);

        var forgedDigest = CreateNonResourceClaim(kind) with
        {
            Outcome = WorkerClaimOutcome.Proven,
            Reason = WorkerClaimReason.None,
            Certainty = WorkerEffectEvidenceCertainty.TrustedCompleteBoundary,
            EvidenceSha256 = new string('a', 64),
        };
        var tamperedOutcome = valid with
        {
            Outcome = WorkerClaimOutcome.Proven,
            Reason = WorkerClaimReason.None,
            Certainty = WorkerEffectEvidenceCertainty.TrustedCompleteBoundary,
        };
        var tamperedReason = valid with { Reason = WorkerClaimReason.EffectSummaryIncomplete };
        var tamperedCertainty = incomplete with { Certainty = WorkerEffectEvidenceCertainty.TrustedCompleteBoundary };

        using (Assert.EnterMultipleScope())
        {
            foreach (var tampered in new[] { forgedDigest, tamperedOutcome, tamperedReason, tamperedCertainty })
            {
                var error = Assert.Throws<InvalidDataException>(() => CompilerEffectClaimArtifactCodec.Validate(tampered));
                Assert.That(error!.Message, Is.EqualTo("Compiler effect-claim evidence digest is invalid."));
            }
        }
    }

    private static CompilerEffectClaimArtifact CreateNonResourceClaim(WorkerEffectContractKind kind)
    {
        return new CompilerEffectClaimArtifact
        {
            ClaimId = $"seal-guard-{kind}",
            ContractKind = kind,
            Outcome = WorkerClaimOutcome.Unknown,
            Reason = WorkerClaimReason.CounterexampleNotReplayable,
            Certainty = WorkerEffectEvidenceCertainty.Unavailable,
            Constraint = new CompilerEffectConstraintArtifact(),
            Evidence = $"seal-guard-{kind}:evidence",
        };
    }

    private static CompilerEffectClaimArtifact CreateClaim()
    {
        return new CompilerEffectClaimArtifact
        {
            ClaimId = "seal-guard-control",
            ContractKind = WorkerEffectContractKind.AllowedExceptions,
            Outcome = WorkerClaimOutcome.Unknown,
            Reason = WorkerClaimReason.CounterexampleNotReplayable,
            Certainty = WorkerEffectEvidenceCertainty.Unavailable,
            Constraint = new CompilerEffectConstraintArtifact { AllowedExceptionTypes = ["T:System.InvalidOperationException"] },
            Evidence = "seal-guard-control:exception-unavailable",
        };
    }
}
