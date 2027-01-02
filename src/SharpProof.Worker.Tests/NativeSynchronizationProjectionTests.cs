using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NativeSynchronizationProjectionTests
{
    [TestCase("reachable", false, "Refuted")]
    [TestCase("unreachable", false, "Proven")]
    [TestCase("reachable", true, "Proven")]
    [TestCase("approximation", false, "Unknown")]
    [TestCase("loop", false, "Refuted")]
    [TestCase("loop", true, "Proven")]
    public async Task SyntheticPrefix(string shape, bool permitted, string expected)
    {
        ArgumentNullException.ThrowIfNull(shape);

        await InstallAsync();
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        var site = factory.CreateOperation("original-lock");
        var receiver = factory.Null(factory.ObjectType);
        if (shape == "unreachable")
        {
            builder.Return(entry, site);
            var dead = builder.CreateBlock("dead");
            builder.Lock(dead, site, receiver);
            builder.Return(dead, site);
        }
        else if (shape == "approximation")
        {
            var flag = factory.CreateVariable("approx", factory.BooleanType);
            builder.Havoc(entry, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag);
            var locked = builder.CreateBlock("locked");
            var done = builder.CreateBlock("done");
            builder.Branch(entry, site, factory.Variable(flag), done, locked);
            builder.Return(done, site);
            builder.Lock(locked, site, receiver);
            builder.Return(locked, site);
        }
        else if (shape == "loop")
        {
            var loop = builder.CreateBlock("loop");
            builder.Goto(entry, site, loop);
            builder.Lock(loop, site, receiver);
            builder.Goto(loop, site, loop);
        }
        else
        {
            builder.Lock(entry, site, receiver);
            builder.Return(entry, site);
        }
        var candidate = new PassiveCallableCandidate("synthetic", builder.Build(), [], null, [], []);
        var result = await NativeEffectSiteVerifier.VerifySynchronizationProjectionAsync(
            candidate,
            permitted ? WorkerEffectCapabilitySet.Synchronization : WorkerEffectCapabilitySet.None,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Check(result, expected);
        if (expected == "Refuted")
        {
            Assert.That(result.LockWitness, Is.EqualTo(site));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OwnedSourceHelper(bool loop)
    {
        await InstallAsync();
        var fixture = await LoadSynchronizationFixtureAsync(
            loop ? "synchronization-projection-helper-loop" : "synchronization-projection-helper"
        );
        var source = fixture.Source;
        var preparation = Prepare(source);
        var claim = preparation.EffectClaims.Single();
        var result = await NativeEffectSiteVerifier.VerifySynchronizationShadowAsync(
            preparation,
            claim.ClaimId,
            WorkerEffectCapabilitySet.None,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Check(result, "Refuted");
        await GoldenTest.CompareAsync(fixture, "Refuted", TestContext.CurrentContext.CancellationToken);

        Assert.That(
            preparation
                .Total!.Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrLockInstruction>()
                .Any(instruction => instruction.Operation == result.LockWitness),
            Is.True
        );
        Assert.That(preparation.Total.Program.Factory.GetOperationInfo(result.LockWitness!.Value).SourceSpan, Is.Not.Null);

        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation)!;

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyAllocationsAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.Not.TypeOf<ProvenOutcome>()
        );
    }

    [TestCase("baseline", "Proven")]
    [TestCase("wrong-id", "Unknown")]
    [TestCase("wrong-mask", "Unknown")]
    [TestCase("missing-validation", "Unknown")]
    [TestCase("wrong-contract", "Unknown")]
    [TestCase("invalid-constraint", "Unknown")]
    [TestCase("changed-mask", "Unknown")]
    [TestCase("entry-incomplete", "Unknown")]
    [TestCase("other-category", "Unknown")]
    public async Task ClaimAdmission(string mutation, string expected)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        await InstallAsync();
        var fixture = await LoadSynchronizationFixtureAsync("synchronization-projection-baseline");
        var source =
            mutation == "other-category"
                ? fixture.Source.Replace("SharpProofCapability.None", "SharpProofCapability.IO", StringComparison.Ordinal)
                : fixture.Source;
        var preparation = Prepare(source);
        var claim = preparation.EffectClaims.Single();
        var claimId = claim.ClaimId;
        var expectedMask = mutation == "other-category" ? WorkerEffectCapabilitySet.IO : WorkerEffectCapabilitySet.None;
        switch (mutation)
        {
            case "wrong-id":
                claimId = "foreign";
                break;
            case "wrong-mask":
                expectedMask = WorkerEffectCapabilitySet.Synchronization;
                break;
            case "missing-validation":
                preparation = preparation with { Total = preparation.Total! with { ValidEffectClaimIds = [] } };
                break;
            case "wrong-contract":
                {
                    claim = claim with { ContractKind = WorkerEffectContractKind.ZeroAllocations };
                    preparation = preparation with
                    {
                        EffectClaims = preparation.EffectClaims.ReplaceReference(preparation.EffectClaims.Single(), claim),
                    };
                }
                break;
            case "invalid-constraint":
                {
                    claim = claim with { Constraint = claim.Constraint with { AllowedEffects = WorkerEffectSet.Allocates } };
                    preparation = preparation with
                    {
                        EffectClaims = preparation.EffectClaims.ReplaceReference(preparation.EffectClaims.Single(), claim),
                    };
                }
                break;
            case "changed-mask":
                {
                    claim = claim with
                    {
                        Constraint = claim.Constraint with { AllowedCapabilities = WorkerEffectCapabilitySet.Synchronization },
                    };
                    preparation = preparation with
                    {
                        EffectClaims = preparation.EffectClaims.ReplaceReference(preparation.EffectClaims.Single(), claim),
                    };
                }
                CompilerEffectClaimArtifactCodec.Seal(claim);
                break;
            case "entry-incomplete":
                preparation = preparation with { Total = preparation.Total! with { EffectsCompleteAtEntry = false } };
                break;
        }
        var result = await NativeEffectSiteVerifier.VerifySynchronizationShadowAsync(
            preparation,
            claimId,
            expectedMask,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Check(result, expected);
        if (mutation == "baseline")
        {
            await GoldenTest.CompareAsync(fixture, "Proven", TestContext.CurrentContext.CancellationToken);
        }
    }

    [Test]
    public async Task DeepRequiresBeyondDepthBudgetStillProves()
    {
        await InstallAsync();
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var input = factory.CreateVariable("entry:0", type);
        var current = factory.CreateVariable("current:0", type);
        var old = factory.CreateVariable("old:0", type);
        IrTerm condition = factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(input), factory.Integer(type, 0));
        for (var index = 0; index < 8; index++)
        {
            var comparison = factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(input), factory.Integer(type, index + 1));
            condition = factory.Binary(IrBinaryOperator.AndAlso, condition, comparison);
        }

        Assert.That(IrTermAnalysis.GetDepth(condition), Is.GreaterThan(1));

        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var site = factory.CreateOperation("deep-requires");
        builder.Return(entry, site);
        var candidate = new PassiveCallableCandidate(
            "depth",
            builder.Build(),
            [new(input, current, old)],
            null,
            [new(condition, factory.Boolean(true), site)],
            []
        );
        var result = await NativeEffectSiteVerifier.VerifySynchronizationProjectionAsync(
            candidate,
            WorkerEffectCapabilitySet.None,
            new WorkerBudgets { MaximumExpressionDepth = 1 },
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        // The capability projection no longer pre-rejects deep Requires clauses: the
        // builder work budget and solver rlimits bound that work downstream, so even a
        // MaximumExpressionDepth of 1 proves here instead of abstaining.
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    private static async Task<GoldenCase> LoadSynchronizationFixtureAsync(string name)
    {
        ArgumentNullException.ThrowIfNull(name, nameof(name));
        return await GoldenTest.LoadAsync("worker", name, TestContext.CurrentContext.CancellationToken);
    }

    private static CompilerCallablePreparation Prepare(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single();
    }

    private static Task InstallAsync()
    {
        return SharpProof.Host.ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, TestContext.CurrentContext.CancellationToken);
    }

    private static void Check(PassiveCallableCheckResult result, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(result);
        var actual =
            result.Outcome is ProvenOutcome ? "Proven"
            : result.Outcome is RefutedOutcome ? "Refuted"
            : "Unknown";
        TestContext.Out.WriteLine($"expected={expected} actual={actual} reason={result.Reason} lock={result.LockWitness}");
        Assert.That(actual, Is.EqualTo(expected));
        if (expected != "Refuted")
        {
            Assert.That(result.LockWitness, Is.Null);
        }
    }
}
