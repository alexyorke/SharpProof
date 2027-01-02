using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NativeCompilerAdmissionBoundaryTests
{
    [TestCase("sizeof(T)", "Contract.Result<int>() > 0")]
    [TestCase("sizeof(Empty)", "Contract.Result<int>() > 0")]
    [TestCase("sizeof(nint)", "Contract.Result<int>() == 4 || Contract.Result<int>() == 8")]
    [TestCase("sizeof(void*)", "Contract.Result<int>() == 4 || Contract.Result<int>() == 8")]
    [TestCase("sizeof(delegate*<void>)", "Contract.Result<int>() == 4 || Contract.Result<int>() == 8")]
    public async Task UnsafeSizeOfPreservesRuntimeIndependentBounds(string expression, string condition)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(condition);

        var preparation = Prepare(
            "using SharpProof.Attributes; public struct Empty { } public static class Subject { "
                + "public static unsafe int Target<T>() where T : unmanaged { Contract.Ensures("
                + condition
                + "); return "
                + expression
                + "; } }",
            allowUnsafe: true
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var outcome = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome.Outcome, Is.TypeOf<ProvenOutcome>(), outcome.Reason.ToString());
    }

    [TestCase("allocation")]
    [TestCase("purity")]
    [TestCase("effects")]
    public async Task AnOrdinaryPostconditionDoesNotAuthorizeAnEffectCheck(string contract)
    {
        ArgumentNullException.ThrowIfNull(contract);

        var preparation = Prepare(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(int x) {
                    Contract.Ensures(Contract.Result<int>() == x);
                    return x;
                }
            }
            """
        );

        Assert.That(preparation.Total, Is.Not.Null);
        Assert.That(preparation.EffectClaims, Is.Empty);

        var budgets = new WorkerBudgets();
        var result = contract switch
        {
            "allocation" => await NativeEffectSiteVerifier.VerifyAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            "purity" => await NativeEffectSiteVerifier.VerifyPurityAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            _ => await NativeEffectSiteVerifier.VerifyEffectContractAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
        };
        AssertUnknown(result, WorkerClaimReason.UnsupportedContract);
    }

    [Test]
    public async Task ACompilerRejectedAssumptionCannotAuthorizeCapabilities()
    {
        var preparation = Prepare(
            """
            using SharpProof.Attributes;
            public static class Subject {
                [AllowedCapabilities(SharpProofCapability.None)]
                public static int Target(int x) {
                    Contract.Assume(System.Math.Abs(x) > 0);
                    Contract.Ensures(Contract.Result<int>() == x);
                    return x;
                }
            }
            """
        );

        Assert.That(preparation.Total, Is.Null);
        Assert.That(preparation.EffectClaims.Single().ContractKind, Is.EqualTo(WorkerEffectContractKind.AllowedCapabilities));
        AssertUnknown(
            await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(
                preparation,
                new WorkerBudgets(),
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            WorkerClaimReason.UnsupportedContract
        );
    }

    [TestCase(64)]
    [TestCase(65)]
    public async Task ActualRequiresRespectsTheDefaultDepthBoundary(int depth)
    {
        var predicate = string.Join(" & ", Enumerable.Repeat("x", depth));
        var preparation = Prepare(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [ZeroAllocations, EnforcePure, DoesNotThrow]
                public static bool Target(bool x) {
                    Contract.Requires({{predicate}});
                    return x;
                }
            }
            """
        );

        Assert.That(preparation.Total, Is.Not.Null);

        var total = preparation.Total!;

        Assert.That(total.IsBodyAbstraction, Is.False);
        Assert.That(total.EffectsCompleteAtEntry, Is.True);
        Assert.That(preparation.EffectClaims, Has.Length.EqualTo(3));
        Assert.That(preparation.EffectClaims.All(claim => total.ValidEffectClaimIds.Contains(claim.ClaimId)), Is.True);

        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(candidate!.Requires, Has.Length.EqualTo(1));
        Assert.That(IrTermAnalysis.GetDepth(candidate.Requires.Single().Value), Is.EqualTo(depth));
        Assert.That(IrTermAnalysis.GetDepth(candidate.Requires.Single().Safe), Is.LessThanOrEqualTo(depth));

        var budgets = new WorkerBudgets();

        Assert.That(budgets.MaximumExpressionDepth, Is.EqualTo(64));

        var checks = ImmutableArray.Create(
            await NativeEffectSiteVerifier.VerifyAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            await NativeEffectSiteVerifier.VerifyPurityAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            await NativeExceptionEffectVerifier.VerifyAsync(
                preparation,
                budgets,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        );
        for (var index = 0; index < checks.Length; index++)
        {
            var check = checks[index];
            // The site/purity verifiers no longer pre-reject deep Requires clauses:
            // the builder work budget and solver rlimits bound that work downstream, so
            // depth 65 proves there. The exception-effect verifier (index 2) keeps its
            // boundary on this base; its own removal is PR #2969.
            if (depth == 65 && index == 2)
            {
                AssertUnknown(check, WorkerClaimReason.UnsupportedExpression);
            }
            else
            {
                Assert.That(check.Outcome, Is.TypeOf<ProvenOutcome>(), check.Reason.ToString());
                Assert.That(check.Reason, Is.EqualTo(WorkerClaimReason.None));
                Assert.That(check.QueryCompleted, Is.False);
            }
        }
    }

    private static string DeepBoolRequires() => string.Join(" & ", Enumerable.Repeat("x", 100));

    [Test]
    public async Task DeepRequiresPurityAndAllocationsProveDespiteExpressionDepth()
    {
        var preparation = Prepare(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [ZeroAllocations, EnforcePure]
                public static bool Target(bool x) {
                    Contract.Requires({{DeepBoolRequires()}});
                    return x;
                }
            }
            """
        );

        var budgets = new WorkerBudgets();
        var purity = await NativeEffectSiteVerifier.VerifyPurityAsync(
            preparation,
            budgets,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var allocations = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            budgets,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>(), purity.Reason.ToString());
        Assert.That(allocations.Outcome, Is.TypeOf<ProvenOutcome>(), allocations.Reason.ToString());
    }

    [Test]
    public async Task DeepRequiresCapabilitiesProveDespiteExpressionDepth()
    {
        var preparation = Prepare(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [AllowedCapabilities(SharpProofCapability.None)]
                public static bool Target(bool x) {
                    Contract.Requires({{DeepBoolRequires()}});
                    return x;
                }
            }
            """
        );

        var result = await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [Test]
    public async Task DeepRequiresAllocatingBodyStaysRefuted()
    {
        var preparation = Prepare(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [ZeroAllocations]
                public static bool Target(bool x) {
                    Contract.Requires({{DeepBoolRequires()}});
                    var a = new int[1];
                    a[0] = x ? 1 : 0;
                    return a[0] == 0;
                }
            }
            """
        );

        var result = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
    }

    [Test]
    public async Task DeepRequiresEffectContractProvesDespiteExpressionDepth()
    {
        var preparation = Prepare(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [EffectContract(SharpProofEffect.None, Complete = true)]
                public static bool Target(bool x) {
                    Contract.Requires({{DeepBoolRequires()}});
                    return x;
                }
            }
            """
        );

        var result = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    private static CompilerCallablePreparation Prepare(string source, bool allowUnsafe = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = allowUnsafe
            ? TestCompilation.Create("NativeAdmissionBoundary", [("Subject.cs", source)], allowUnsafe: true)
            : TestCompilation.CreateExact("NativeAdmissionBoundary", [("Subject.cs", source)]);
        CompilationAssert.NoErrors(compilation);
        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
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

    private static void AssertUnknown(PassiveCallableCheckResult result, WorkerClaimReason reason)
    {
        ArgumentNullException.ThrowIfNull(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.Null);
            Assert.That(result.Reason, Is.EqualTo(reason));
            Assert.That(result.EntryModel, Is.Empty);
            Assert.That(result.Core, Is.Empty);
            Assert.That(result.BodyAssumptions, Is.Empty);
            Assert.That(result.QueryCompleted, Is.False);
        }
    }
}
