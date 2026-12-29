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
    [TestCase(3, true)]
    [TestCase(3, true, true)]
    [TestCase(IrTypeInfo.MaximumDepth - 1, false)]
    [TestCase(IrTypeInfo.MaximumDepth, false)]
    [TestCase(IrTypeInfo.MaximumDepth - 1, true, true)]
    [TestCase(IrTypeInfo.MaximumDepth, true, true)]
    public async Task LegalSequenceTypesRespectTheNativeModuleAdmissionDomain(int depth, bool resultBinding, bool assignResult = false)
    {
        var factory = new IrFactory();
        var element = factory.IntegerType;
        for (var level = 1; level < depth; level++)
        {
            element = factory.GetOrCreateSequenceType(element);
        }
        var type = factory.GetOrCreateSequenceType(element);
        // Nested results require the canonical assignment even when returning null.
        var rejected = depth >= IrTypeInfo.MaximumDepth || resultBinding && depth > 1 && !assignResult;
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        var site = factory.CreateOperation("typed-module-return");
        var binding = new PassiveParameterBinding(
            factory.CreateVariable("entry", type),
            factory.CreateVariable("current", type),
            factory.CreateVariable("old", type)
        );
        var returned = resultBinding ? factory.CreateVariable("result", type) : (IrVarId?)null;
        if (assignResult && returned is { } resultVariable)
        {
            builder.Assign(block, site, resultVariable, factory.Null(type));
            builder.Return(block, site, factory.Variable(resultVariable));
        }
        else
        {
            builder.Return(block, site, resultBinding ? factory.Null(type) : null);
        }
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
