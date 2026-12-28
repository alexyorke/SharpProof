using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task ActualCovariantArrayStoreUnknownKindHasItsFrameworkExceptionLabel()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [AllowedExceptions(typeof(System.Exception))]
                public static void Target(object[] values, object value) { values[0] = value; }
            }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single();

        Assert.That(preparation.IsSuccess, Is.True, preparation.FailureReason.ToString());
        Assert.That(preparation.Total, Is.Not.Null);

        var total = preparation.Total!;
        var instructions = total.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        var faults = instructions
            .OfType<IrThrowInstruction>()
            .Where(instruction => instruction.ExceptionKind == IrExceptionKind.Unknown)
            .ToImmutableArray();

        // The store's own type check, and the unknown call an array of an
        // interface may make to ask the value for that interface.
        Assert.That(faults, Has.Length.EqualTo(2));

        var kind = faults[0].ExceptionKind;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(total.IsBodyAbstraction, Is.False);
            Assert.That(
                instructions.OfType<IrHavocInstruction>().Any(instruction => instruction.Origin == IrHavocOrigin.Approximation),
                Is.True
            );
            Assert.That(total.ExceptionConstraints.Single().AllowedKinds, Does.Contain(kind));
            Assert.That(IrExceptionKindFacts.MetadataName(kind), Is.EqualTo("System.Exception"));
        }

        using var project = await TestProject.CreateAsync(source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = AssertClaimVerdict(response, WorkerClaimOutcome.Proven, WorkerClaimReason.None, WorkerVacuityKind.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.CompleteMayEffectSummary));
            Assert.That(result.ProofCore, Is.Not.Empty);
            Assert.That(result.EffectWitness, Is.Null);
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }
}
