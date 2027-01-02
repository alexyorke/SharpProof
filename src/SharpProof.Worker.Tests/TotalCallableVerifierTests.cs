using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class TotalCallableVerifierTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task CallerOwnedBackendSupportsRepeatedNativeVerification(bool entryOnly)
    {
        using var project = await ShadowTestProject.CreateAsync(CompilerTotalCallableArtifactTests.DiamondSource);
        var preparation = project.Snapshot.Callables.Single();
        var budgets = project.Request.Budgets;
        using var backend = new TrackingBackend(
            entryOnly ? preparation.TotalEntry!.Factory : preparation.Total!.Program.Factory,
            budgets.QueryRlimit
        );
        var resourceBudget = new MethodResourceBudget(() => backend.ConsumedResourceCount, budgets.QueryRlimit, budgets.MethodRlimit);
        for (var run = 0; run < 2; run++)
        {
            if (entryOnly)
            {
                var entry = await TotalCallableVerifier.VerifyEntryAsync(
                    preparation,
                    budgets,
                    TestContext.CurrentContext.CancellationToken,
                    backend,
                    resourceBudget
                );
                Assert.That(entry.Kind, Is.EqualTo(CallableEntryFeasibilityKind.Feasible));
            }
            else
            {
                var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
                await TotalCallableVerifier.VerifyAsync(
                    preparation,
                    budgets,
                    check =>
                    {
                        ArgumentNullException.ThrowIfNull(check);
                        checkBuilder[check.ClaimId] = check;
                    },
                    null,
                    TestContext.CurrentContext.CancellationToken,
                    backend,
                    resourceBudget,
                    () => backend.ConsumedResourceCount
                );
                var checks = checkBuilder.ToImmutable();
                Assert.That(checks.Values.Count(check => check.Evidence.Outcome is ProvenOutcome), Is.EqualTo(1));
                Assert.That(checks.Values.Count(check => check.Evidence.Outcome is RefutedOutcome), Is.EqualTo(1));
            }
            Assert.That(backend.Disposed, Is.False);
        }

        Assert.That(backend.QueryCount, Is.GreaterThanOrEqualTo(2));
        Assert.That(backend.ConsumedResourceCount, Is.GreaterThan(0));
    }

    [Test]
    public async Task SharedMethodBudgetCannotResetBetweenNativeInvocations()
    {
        using var project = await ShadowTestProject.CreateAsync(CompilerTotalCallableArtifactTests.DiamondSource);
        var preparation = project.Snapshot.Callables.Single();
        var budgets = project.Request.Budgets;
        using var backend = new TrackingBackend(preparation.Total!.Program.Factory, budgets.QueryRlimit);
        var resourceBudget = new MethodResourceBudget(null, budgets.QueryRlimit, budgets.QueryRlimit);
        for (var run = 0; run < 2; run++)
        {
            var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
            await TotalCallableVerifier.VerifyAsync(
                preparation,
                budgets,
                check =>
                {
                    ArgumentNullException.ThrowIfNull(check);
                    checkBuilder[check.ClaimId] = check;
                },
                null,
                TestContext.CurrentContext.CancellationToken,
                backend,
                resourceBudget
            );
            var checks = checkBuilder.ToImmutable();
            Assert.That(checks.Values.Select(check => check.Evidence.Reason), Is.All.EqualTo(WorkerClaimReason.ResourceLimit));
            Assert.That(checks.Values.Any(check => check.Evidence.Outcome is ProvenOutcome or RefutedOutcome), Is.False);
        }

        Assert.That(backend.QueryCount, Is.EqualTo(1));
        Assert.That(backend.Disposed, Is.False);
    }

    private static string DeepRequiresSource(string ensures)
    {
        var deep = string.Join(" + ", Enumerable.Repeat("1", 70));
        return "using SharpProof.Attributes; public static class Subject { public static int Target(int x) { "
            + "Contract.Requires(x + " + deep + " == x + 70); "
            + ensures
            + " return x; } }";
    }

    [Test]
    public async Task DeepRequiresStillProvesSimpleEnsures()
    {
        using var project = await ShadowTestProject.CreateAsync(
            DeepRequiresSource("Contract.Ensures(Contract.Result<int>() == x); ")
        );
        var preparation = project.Snapshot.Callables.Single();
        var checks = ImmutableArray.CreateBuilder<TotalCallableClaimCheck>();
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            project.Request.Budgets,
            check => checks.Add(check),
            null,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(checks.ToImmutable().Single(check => check.Checked).Evidence.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task DeepRequiresFalseEnsuresIsNotProven()
    {
        using var project = await ShadowTestProject.CreateAsync(
            DeepRequiresSource("Contract.Ensures(Contract.Result<int>() == x + 1); ")
        );
        var preparation = project.Snapshot.Callables.Single();
        var checks = ImmutableArray.CreateBuilder<TotalCallableClaimCheck>();
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            project.Request.Budgets,
            check => checks.Add(check),
            null,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(checks.ToImmutable().Single(check => check.Checked).Evidence.Outcome, Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task DeepRequiresEntryStillFeasible()
    {
        using var project = await ShadowTestProject.CreateAsync(
            DeepRequiresSource("Contract.Ensures(Contract.Result<int>() == x); ")
        );
        var preparation = project.Snapshot.Callables.Single();

        var entry = await TotalCallableVerifier.VerifyEntryAsync(
            preparation,
            project.Request.Budgets,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(entry.Kind, Is.EqualTo(CallableEntryFeasibilityKind.Feasible));
    }

    private sealed class TrackingBackend : ISmtBackend, IDisposable
    {
        private readonly CallableSolverSession _session;

        internal TrackingBackend(IrFactory factory, uint queryRlimit)
        {
            ArgumentNullException.ThrowIfNull(factory);
            _session = new(factory, new IrSmtBackendOptions(queryRlimit));
        }

        internal int QueryCount { get; private set; }
        internal bool Disposed { get; private set; }
        internal long ConsumedResourceCount => _session.ConsumedResourceCount;

        public async Task<BackendCheckResult> CheckAsync(VerificationQuery query, CancellationToken cancellationToken)
        {
            await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false);
            QueryCount++;
            return await _session.CheckAsync(query, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _session.Dispose();
            Disposed = true;
            GC.SuppressFinalize(this);
        }
    }

    [TestCase("throw", CallableEntryFeasibilityKind.Feasible, PassiveCallableFeasibilityKind.NoModeledNormalReturn)]
    [TestCase("loop", CallableEntryFeasibilityKind.Feasible, PassiveCallableFeasibilityKind.Unknown)]
    [TestCase("contradictory", CallableEntryFeasibilityKind.Contradictory, PassiveCallableFeasibilityKind.ContradictoryEntry)]
    public async Task EntryPublicationDoesNotUseNormalReturnEvidence(string scenario, int entryKind, int normalKind)
    {
        ArgumentNullException.ThrowIfNull(scenario);

        var source =
            scenario == "loop"
                ? WorkerVcLoopTests.BeyondSearchSource
                : """
                    using SharpProof.Attributes;
                    public static class Subject {
                        public static int Target(int x) {
                            Contract.Requires(x > 0 && x < 0);
                            Contract.Ensures(false);
                            throw null!;
                        }
                    }
                    """;
        if (scenario == "throw")
        {
            source = source.Replace("Contract.Requires(x > 0 && x < 0);", "", StringComparison.Ordinal);
        }
        using var project = await ShadowTestProject.CreateAsync(source);
        var preparation = project.Snapshot.Callables.Single();
        CallableEntryFeasibility? entry = null;
        var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            project.Request.Budgets,
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                checkBuilder[check.ClaimId] = check;
            },
            value =>
            {
                ArgumentNullException.ThrowIfNull(value);
                entry = value;
            },
            TestContext.CurrentContext.CancellationToken
        );
        var checks = checkBuilder.ToImmutable();

        Assert.That(entry, Is.Not.Null);
        Assert.That((int)entry!.Kind, Is.EqualTo(entryKind));
        Assert.That(checks.Values.Select(check => (int)check.Feasibility), Is.All.EqualTo(normalKind));
        if (scenario == "contradictory")
        {
            Assert.That(entry.ProofCore, Is.Not.Empty);
            Assert.That(entry.UsedAssumptionIds, Is.EquivalentTo(preparation.Entry.Assumptions.Select(assumption => assumption.Id)));
        }
        else
        {
            Assert.That(entry.ProofCore, Is.Empty);
        }
    }

    [Test]
    public async Task EntryPublicationSurvivesCancellationBeforeNormalQuery()
    {
        using var project = await ShadowTestProject.CreateAsync(CompilerTotalCallableArtifactTests.DiamondSource);
        using var cancellation = new CancellationTokenSource();
        CallableEntryFeasibility? entry = null;
        var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);

        await Assert.ThatAsync(
            async () =>
                await TotalCallableVerifier.VerifyAsync(
                    project.Snapshot.Callables.Single(),
                    project.Request.Budgets,
                    check =>
                    {
                        ArgumentNullException.ThrowIfNull(check);
                        checkBuilder[check.ClaimId] = check;
                    },
                    value =>
                    {
                        ArgumentNullException.ThrowIfNull(value, nameof(value));
                        entry = value;
                        cancellation.Cancel();
                    },
                    cancellation.Token
                ),
            Throws.TypeOf<OperationCanceledException>()
        );

        var checks = checkBuilder.ToImmutable();

        Assert.That(entry!.Kind, Is.EqualTo(CallableEntryFeasibilityKind.Feasible));
        Assert.That(checks.Values.All(check => !check.Checked), Is.True);
    }

    [Test]
    public async Task TypedVerificationUsesTheTotalProgram()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static ulong Target(ulong x) {
                    Contract.Requires(x == 18446744073709551615UL);
                    Contract.Ensures(Contract.Result<ulong>() == 0UL);
                    return unchecked(x + 1UL);
                }
            }
            """
        );
        var preparation = project.Snapshot.Callables.Single();

        Assert.That(preparation.IsSuccess, Is.True);
        Assert.That(preparation.Total, Is.Not.Null);

        var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            project.Request.Budgets,
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                checkBuilder[check.ClaimId] = check;
            },
            TestContext.CurrentContext.CancellationToken
        );
        var checks = checkBuilder.ToImmutable();
        var result = checks.Values.Single();

        Assert.That(result.Enrolled, Is.True);
        Assert.That(result.Checked, Is.True);
        Assert.That(result.Evidence.Outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(result.Feasibility, Is.EqualTo(PassiveCallableFeasibilityKind.Feasible));
        Assert.That(result.Assumptions.Single().Used, Is.True);
    }

    [Test]
    public async Task RefutationPublishesCanonicalTotalEntryValues()
    {
        using var project = await ShadowTestProject.CreateAsync(CompilerTotalCallableArtifactTests.DiamondSource);
        var preparation = project.Snapshot.Callables.Single();
        var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            project.Request.Budgets,
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                checkBuilder[check.ClaimId] = check;
            },
            TestContext.CurrentContext.CancellationToken
        );
        var checks = checkBuilder.ToImmutable();
        var result = checks.Values.Single(check => check.Evidence.Outcome is RefutedOutcome);

        Assert.That(result.Checked, Is.True);
        Assert.That(result.Evidence.EntryModel.Keys, Is.EquivalentTo(preparation.Total!.Parameters.Select(parameter => parameter.Entry)));
        Assert.That(checks.Values.Count(check => check.Evidence.Outcome is ProvenOutcome), Is.EqualTo(1));
    }

    [Test]
    public async Task CancellationAfterFirstProofPreservesPublishedEvidence()
    {
        using var project = await ShadowTestProject.CreateAsync(CompilerTotalCallableArtifactTests.DiamondSource);
        var checkBuilder = ImmutableDictionary.CreateBuilder<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThatAsync(
            async () =>
                await TotalCallableVerifier.VerifyAsync(
                    project.Snapshot.Callables.Single(),
                    project.Request.Budgets,
                    check =>
                    {
                        ArgumentNullException.ThrowIfNull(check);
                        checkBuilder[check.ClaimId] = check;
                        if (check.Checked)
                        {
                            cancellation.Cancel();
                        }
                    },
                    cancellation.Token
                ),
            Throws.TypeOf<OperationCanceledException>()
        );

        var checks = checkBuilder.ToImmutable();

        Assert.That(checks.Values.Count(check => check.Checked), Is.EqualTo(1));
        Assert.That(checks.Values.Single(check => check.Checked).Evidence.Outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(checks.Values.Single(check => !check.Checked).Enrolled, Is.True);
    }
}
