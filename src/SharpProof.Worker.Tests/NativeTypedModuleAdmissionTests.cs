using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NativeTypedModuleAdmissionTests
{
    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(2, true)]
    [TestCase(3, false)]
    public async Task LegalSequenceTypesRespectTheNativeModuleAdmissionDomain(int depth, bool resultBinding)
    {
        var factory = new IrFactory();
        var element = factory.IntegerType;
        for (var level = 1; level < depth; level++)
        {
            element = factory.GetOrCreateSequenceType(element);
        }
        var type = factory.GetOrCreateSequenceType(element);
        var rejected = depth > 2 || resultBinding && depth > 1;
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        var site = factory.CreateOperation("typed-module-return");
        var binding = new PassiveParameterBinding(
            factory.CreateVariable("entry", type),
            factory.CreateVariable("current", type),
            factory.CreateVariable("old", type)
        );
        var returned = resultBinding ? factory.CreateVariable("result", type) : (IrVarId?)null;
        builder.Return(block, site, resultBinding ? factory.Null(type) : null);
        var candidate = new PassiveCallableCandidate("typed-module", builder.Build(), resultBinding ? [] : [binding], returned, [], []);

        Assert.That(factory.GetTypeInfo(type).ElementType, Is.EqualTo(element));

        var built = PassiveCallableVcBuilder.TryBuild(
            candidate,
            out var plan,
            out var failure,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.EqualTo(!rejected));
            Assert.That(failure, Is.EqualTo(rejected ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.None));
            Assert.That(plan == null, Is.EqualTo(rejected));
        }

        var result = await NativeEffectSiteVerifier.VerifyCapabilityProjectionAsync(
            candidate,
            WorkerEffectCapabilitySet.None,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, rejected ? Is.Null : Is.TypeOf<ProvenOutcome>());
            Assert.That(result.Reason, Is.EqualTo(rejected ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.None));
            Assert.That(result.LockWitness, Is.Null);
            Assert.That(result.WriteWitness, Is.Null);
            Assert.That(result.AllocationWitness, Is.Null);
        }
    }
}
