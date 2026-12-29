using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NativeSequenceLocalAdmissionTests
{
    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(2, true)]
    [TestCase(3, false)]
    [TestCase(3, true)]
    [TestCase(IrTypeInfo.MaximumDepth - 1, false)]
    [TestCase(IrTypeInfo.MaximumDepth - 1, true)]
    [TestCase(IrTypeInfo.MaximumDepth, false)]
    [TestCase(IrTypeInfo.MaximumDepth, true)]
    public async Task LegalSequenceLocalDefinitionsRespectTheNativeModuleDomain(int depth, bool havoc)
    {
        await CheckLocalDefinitionAsync("integer", depth, havoc);
    }

    [TestCase("boolean", 1, false)]
    [TestCase("boolean", 1, true)]
    [TestCase("boolean", 2, false)]
    [TestCase("boolean", 2, true)]
    [TestCase("boolean", 3, false)]
    [TestCase("boolean", 3, true)]
    [TestCase("boolean", IrTypeInfo.MaximumDepth, false)]
    [TestCase("boolean", IrTypeInfo.MaximumDepth, true)]
    [TestCase("reference", 1, false)]
    [TestCase("reference", 1, true)]
    [TestCase("reference", 2, false)]
    [TestCase("reference", 2, true)]
    [TestCase("reference", 3, false)]
    [TestCase("reference", 3, true)]
    [TestCase("reference", IrTypeInfo.MaximumDepth, false)]
    [TestCase("reference", IrTypeInfo.MaximumDepth, true)]
    [TestCase("string", 1, false)]
    [TestCase("string", 1, true)]
    [TestCase("string", 2, false)]
    [TestCase("string", 2, true)]
    [TestCase("string", 3, false)]
    [TestCase("string", 3, true)]
    [TestCase("string", IrTypeInfo.MaximumDepth, false)]
    [TestCase("string", IrTypeInfo.MaximumDepth, true)]
    public async Task RemainingLegalSequenceLeafTypesKeepTheSameLocalAdmissionBoundary(string leaf, int depth, bool havoc)
    {
        await CheckLocalDefinitionAsync(leaf, depth, havoc);
    }

    private static async Task CheckLocalDefinitionAsync(string leaf, int depth, bool havoc)
    {
        var factory = new IrFactory();
        var element = leaf switch
        {
            "integer" => factory.IntegerType,
            "boolean" => factory.BooleanType,
            "reference" => factory.ObjectType,
            "string" => factory.StringType,
            _ => throw new InvalidOperationException("Undefined fixture leaf."),
        };
        var type = element;
        for (var level = 0; level < depth; level++)
        {
            type = factory.GetOrCreateSequenceType(type);
        }
        // A rank-one vector adds one level above its leaf.
        var rejected = depth >= IrTypeInfo.MaximumDepth;
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        var site = factory.CreateOperation("sequence-local-definition");
        var local = factory.CreateVariable("local", type);
        if (havoc)
        {
            builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, local);
        }
        else
        {
            builder.Assign(block, site, local, factory.Null(type));
        }
        builder.Return(block, site);
        var program = builder.Build();
        Assert.That(
            program.GetBlock(block).Instructions.First(),
            havoc ? Is.TypeOf<IrHavocInstruction>() : Is.TypeOf<IrAssignInstruction>()
        );
        var candidate = new PassiveCallableCandidate("sequence-local-admission", program, [], null, [], []);
        var accepted = PassiveCallableVcBuilder.TryBuild(
            candidate,
            out var plan,
            out var failure,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(!rejected));
            Assert.That(plan == null, Is.EqualTo(rejected));
            Assert.That(failure, Is.EqualTo(rejected ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.None));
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
