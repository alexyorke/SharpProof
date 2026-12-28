using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ActualNativeProjectionAdmissionTests
{
    [Test]
    public async Task ReceiverFieldWriteKeepsItsEffectWhenOnlyTheWriteSiteIsAvailable()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class Subject {
                private int number;
                [EnforcePure] public int Target(int value) { number = value; return number; }
            }
            """;
        using var project = await CreateProjectAsync(source, "ReceiverFieldProjection");
        var target = project.Snapshot.Callables.Single();
        var claim = target.EffectClaims.Single();
        var actual = await NativeEffectSiteVerifier.VerifyPurityAsync(
            target,
            project.Request.Budgets,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(actual.Outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(actual.WriteWitness, Is.Not.Null);

        var siteOnly = actual with { WriteWitnessRegion = null, ReceiverWriteWitness = false };
        var result = NativeEffectClaims.Project(target, claim.ClaimId, siteOnly);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(result.EffectWitness!.Effects, Is.EqualTo(WorkerEffectSet.WritesReceiverState));
        ValidateRoundTrip(project, result);
    }

    [Test]
    public async Task EffectProjectionRejectsRealEntryRefutationWithoutEffectWitness()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EnforcePure] public static int Target(int value) { return value; }
            }
            """;
        using var project = await CreateProjectAsync(source, "EffectProjectionAdmission");
        var target = project.Snapshot.Callables.Single();
        var claim = target.EffectClaims.Single();
        var actualEffect = await NativeEffectSiteVerifier.VerifyPurityAsync(
            target,
            project.Request.Budgets,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(actualEffect.Outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(actualEffect.Reason, Is.EqualTo(WorkerClaimReason.None));

        var valid = NativeEffectClaims.Project(target, claim.ClaimId, actualEffect);

        Assert.That(valid.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(valid.Reason, Is.EqualTo(WorkerClaimReason.None));
        ValidateRoundTrip(project, valid);

        var candidate = PassiveCallableArtifactAdapter.Enroll(target);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!, project.Request.Budgets.QueryRlimit, project.Request.Budgets.MethodRlimit);
        var actualEntry = await solver.VerifyEntryAsync(cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(actualEntry.Outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(actualEntry.Reason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(actualEntry.ExceptionWitness, Is.Null);
        Assert.That(actualEntry.AllocationWitness, Is.Null);
        Assert.That(actualEntry.LockWitness, Is.Null);
        Assert.That(actualEntry.WriteWitness, Is.Null);

        // Wrong semantic family at the raw projection boundary: never effect evidence.
        var rejected = NativeEffectClaims.Project(target, claim.ClaimId, actualEntry);

        Assert.That(rejected.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(rejected.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        Assert.That(rejected.ProofCore, Is.Empty);
        Assert.That(rejected.Model, Is.Empty);
        Assert.That(rejected.EffectWitness, Is.Null);
        ValidateRoundTrip(project, rejected);
    }

    [Test]
    public async Task EntryProjectionRejectsRealBodyProofWithDisjointInputCore()
    {
        // Existing source-backed sealed-input proof; the native result is not an entry contradiction.
        using var project = await CreateProjectAsync(NativeAliasingBoundaryTests.DistinctSealedSource, "EntryProjectionAdmission");
        var target = project.Snapshot.Callables.Single();
        var candidate = PassiveCallableArtifactAdapter.Enroll(target);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!, project.Request.Budgets.QueryRlimit, project.Request.Budgets.MethodRlimit);
        var actualEntry = await solver.VerifyEntryAsync(cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(actualEntry.Outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(actualEntry.Reason, Is.EqualTo(WorkerClaimReason.None));

        var requires = ImmutableDictionaryCapture.Create(
            target
                .Total!.Clauses.Where(clause => clause.Kind == CompilerContractKind.Requires)
                .Select(
                    (clause, ordinal) =>
                        clause is null
                            ? throw new System.ArgumentNullException(nameof(clause))
                            : (
                                (
                                    Label: "requires:" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    Id: clause.AssumptionId!
                                )
                            )
                ),
            row => row.Label,
            row => row.Id,
            StringComparer.Ordinal
        );
        var valid = TotalCallableVerifier.ProjectEntry(actualEntry, requires);

        Assert.That(valid.Kind, Is.EqualTo(CallableEntryFeasibilityKind.Feasible));
        Assert.That(valid.Reason, Is.EqualTo(WorkerClaimReason.None));

        var actualBody = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(actualBody.Outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(actualBody.Reason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(actualBody.Core.Any(label => label.StartsWith("input:disjoint:", StringComparison.Ordinal)), Is.True);

        // Wrong semantic family: reject the actual body proof rather than enrolling it as an entry proof.
        var rejected = TotalCallableVerifier.ProjectEntry(actualBody, requires);

        Assert.That(rejected.Kind, Is.EqualTo(CallableEntryFeasibilityKind.Unknown));
        Assert.That(rejected.Reason, Is.EqualTo(WorkerClaimReason.MalformedBackendResult));
        Assert.That(rejected.ProofCore, Is.Empty);
        Assert.That(rejected.UsedAssumptionIds, Is.Empty);
    }

    [Test]
    public async Task ClaimProjectionRejectsActualOtherCallablePublication()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                public static int First(int value) { Contract.Ensures(Contract.Result<int>() == value); return value; }
                public static int Second(int value) { Contract.Ensures(Contract.Result<int>() == value + 1); return value; }
            }
            """;
        using var project = await CreateProjectAsync(source, "CallableProjectionAdmission");
        var targets = project.Snapshot.Callables;

        Assert.That(targets, Has.Length.EqualTo(2));

        var checkBuilder = ImmutableArray.CreateBuilder<(CompilerCallablePreparation Target, TotalCallableClaimCheck Check)>();
        foreach (var target in targets)
        {
            TotalCallableClaimCheck? actual = null;
            await TotalCallableVerifier.VerifyAsync(
                target,
                project.Request.Budgets,
                check =>
                {
                    System.ArgumentNullException.ThrowIfNull(check);
                    actual = check;
                },
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(actual, Is.Not.Null);
            Assert.That(actual!.Checked, Is.True);
            Assert.That(actual.Enrolled, Is.True);
            Assert.That(actual.Evidence.Reason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(actual.Evidence.Outcome is ProvenOutcome or RefutedOutcome, Is.True);
            var valid = CallableClaimResultAssembler.FromTotal(target, actual);
            Assert.That(
                valid.Outcome,
                Is.EqualTo(actual.Evidence.Outcome is ProvenOutcome ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted)
            );
            Assert.That(valid.Reason, Is.EqualTo(WorkerClaimReason.None));
            checkBuilder.Add((target, actual));
        }
        var checks = checkBuilder.ToImmutable();

        Assert.That(
            checks.Select(item => item.Check.Evidence.Outcome!.GetType()),
            Is.EquivalentTo(ImmutableArray.Create(typeof(ProvenOutcome), typeof(RefutedOutcome)))
        );
        Assert.Throws<ArgumentException>(new Action(() => CallableClaimResultAssembler.FromTotal(checks[0].Target, checks[1].Check)));
        Assert.Throws<ArgumentException>(new Action(() => CallableClaimResultAssembler.FromTotal(checks[1].Target, checks[0].Check)));
    }

    private static async Task<ShadowTestProject> CreateProjectAsync(string source, string assemblyName)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyName);
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.CreateExact(assemblyName, [("Subject.cs", source)]);
        TestCompilation.AssertNoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        return await ShadowTestProject.CreateAsync(artifact);
    }

    private static void ValidateRoundTrip(ShadowTestProject project, WorkerClaimResult result)
    {
        System.ArgumentNullException.ThrowIfNull(project);
        System.ArgumentNullException.ThrowIfNull(result);
        var target = project.Snapshot.Callables.Single();
        var reason = WorkerResultAssembler.ProjectCallableReason([result]);
        var callable = new WorkerCallableResult
        {
            CallableId = target.Entry.CallableId,
            Coverage = reason == WorkerCallableCoverageReason.None ? WorkerCallableCoverage.Complete : WorkerCallableCoverage.Incomplete,
            Reason = reason,
            Assumptions = target.Entry.Assumptions,
        };
        Assert.That(WorkerResultAssembler.TryProjectRunState([callable], [result], [], out var status, out var failure), Is.True);
        var response = WorkerResultAssembler.Create(
            project.Bind().InputHash,
            project.Snapshot.CompilerManifest.Manifest,
            status,
            failure,
            [callable],
            [result],
            project.Request.Budgets,
            WorkerCacheStatus.Disabled,
            0
        );
        var validation = WorkerProtocolJson.Validate(response, response.InputHash, response.Manifest);
        Assert.That(validation.IsValid, Is.True, string.Join(", ", validation.Errors.Select(error => error.Code)));
        var json = WorkerProtocolJson.SerializeResponse(response);
        var roundTrip = WorkerProtocolJson.DeserializeResponse(json)
            ?? throw new AssertionException("The canonical response did not deserialize.");
        Assert.That(WorkerProtocolJson.SerializeResponse(roundTrip), Is.EqualTo(json));
    }
}
