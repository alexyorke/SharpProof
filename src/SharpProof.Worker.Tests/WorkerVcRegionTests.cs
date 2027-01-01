using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerVcRegionTests
{
    [TestCase(9, "Proven")]
    [TestCase(8, "Refuted")]
    public async Task ConditionalRethrowPreservesTheFaultAndFinallyUpdate(int overflowResult, string expected)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(int days, bool propagate) {
                    Contract.Requires(days == 0 || days == 1 || days == 20);
                    Contract.Ensures(Contract.Result<int>() == (days == 20 ? 156 : !propagate ? 3 : days == 0 ? 7 : {{overflowResult}}));
                    int total = 0;
                    try {
                        try { total = checked((byte)(3100 / days)); }
                        catch (System.ArithmeticException) {
                            total = 2;
                            if (propagate) throw;
                        }
                        finally { total++; }
                    }
                    catch (System.DivideByZeroException) { total += 4; }
                    catch (System.OverflowException) { total += 6; }
                    return total;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();
        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), claim.Reason.ToString());
    }

    internal const string CapturedReturnSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Requires(x == 3);
            Contract.Ensures(Contract.Result<int>() == Contract.Old(x) && x == 7);
            Contract.Ensures(Contract.Result<int>() == 7);
            try { return x; } finally { x = 7; }
        } }
        """;

    internal const string MixedFinallySource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Requires(x == 0 || x == 1);
            Contract.Ensures(Contract.Result<int>() == 7);
            try {
                try { if (x == 0) return 10 / x; x = 3; }
                finally { x = 7; }
            } catch (System.DivideByZeroException) { return x; }
            return x;
        } }
        """;

    internal const string NestedRethrowSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Requires(x == 0 || x == 1);
            Contract.Ensures(Contract.Result<int>() == 7);
            Contract.Ensures(Contract.Result<int>() == 9);
            try {
                try { if (x == 0) return 10 / x; return 20 / (x - 1); }
                catch (System.DivideByZeroException) {
                    try { x = checked((byte)(unchecked(x + 256))); }
                    catch (System.OverflowException) { }
                    throw;
                }
            } catch (System.DivideByZeroException) { return 7; }
            catch (System.OverflowException) { return 9; }
        } }
        """;

    internal const string AssumeRegionSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Assume(x == 0);
            Contract.Ensures(Contract.Result<int>() == 7 && x == 7 && Contract.Old(x) == 0);
            try { try { return 10 / x; } finally { x = 7; } }
            catch (System.DivideByZeroException) { return x; }
        } }
        """;

    internal const string AllThrowSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Requires(x == 0);
            Contract.Ensures(false);
            try { return 10 / x; } finally { x = 7; }
        } }
        """;

    internal const string LocalJoinSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int d) {
            Contract.Ensures(Contract.Result<int>() == 10 / Contract.Old(d));
            int y;
            try { y = 10 / d; } finally { d = 1; }
            return y;
        } }
        """;

    [TestCase("normal")]
    [TestCase("initialized")]
    [TestCase("goto")]
    [TestCase("assume")]
    public async Task NormalOnlyLocalAssignmentSurvivesExceptionalFinallyJoin(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var source = kind switch
        {
            "initialized" => LocalJoinSource.Replace("int y;", "int y = 0;", StringComparison.Ordinal),
            "goto" => LocalJoinSource.Replace("int y;", "int y; goto L; d = 2; L:", StringComparison.Ordinal),
            "assume" => LocalJoinSource.Replace(
                "Contract.Ensures(",
                "Contract.Assume(d == 2); Contract.Ensures(Contract.Result<int>() == 5); Contract.Ensures(",
                StringComparison.Ordinal
            ),
            _ => LocalJoinSource,
        };
        using var project = await ShadowTestProject.CreateAsync(source);
        var preparation = project.Snapshot.Callables.Single();

        Assert.That(preparation.Total, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var check = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Outcome, Is.TypeOf<ProvenOutcome>(), check.Reason.ToString());

        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        Assert.That(response.Errors, Is.Empty);

        var ids = preparation
            .Total!.Clauses.Where(clause => clause.Kind == SharpProof.CompilerArtifact.CompilerContractKind.Ensures)
            .Select(clause => clause.ClaimId)
            .ToImmutableHashSet(StringComparer.Ordinal);
        var posts = response.ClaimResults.Where(result => ids.Contains(result.ClaimId)).ToImmutableArray();

        Assert.That(posts.Select(result => result.ClaimId), Is.EquivalentTo(ids));
        Assert.That(posts.Select(result => result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
        if (kind == "assume")
        {
            Assert.That(
                posts.Any(result =>
                    result.Assumptions.Any(assumption =>
                        assumption is null
                            ? throw new System.ArgumentNullException(nameof(assumption))
                            : (assumption.Kind == WorkerAssumptionKind.UserAssume && assumption.Used)
                    )
                ),
                Is.True
            );
        }
    }

    [TestCase("captured-return")]
    [TestCase("mixed-finally")]
    [TestCase("nested-rethrow")]
    [TestCase("assume-region")]
    [TestCase("all-throw")]
    public async Task DecodedRegionCandidatePreservesNormalResultsReplayAndConditionalEvidence(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var source = kind switch
        {
            "captured-return" => CapturedReturnSource,
            "mixed-finally" => MixedFinallySource,
            "nested-rethrow" => NestedRethrowSource,
            "assume-region" => AssumeRegionSource,
            _ => AllThrowSource,
        };
        using var project = await ShadowTestProject.CreateAsync(source);
        var preparation = project.Snapshot.Callables.Single();
        var total = preparation.Total!;

        Assert.That(total, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var feasibility = await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(
            feasibility.Kind,
            Is.EqualTo(kind == "all-throw" ? PassiveCallableFeasibilityKind.NoModeledNormalReturn : PassiveCallableFeasibilityKind.Feasible)
        );

        var proven = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(proven.Outcome, Is.TypeOf<ProvenOutcome>(), proven.Reason.ToString());
        if (kind is "captured-return" or "nested-rethrow")
        {
            var refuted = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);
            Assert.That(refuted.Outcome, Is.TypeOf<RefutedOutcome>(), refuted.Reason.ToString());
            Assert.That(refuted.EntryModel.Keys, Is.EquivalentTo(total.Parameters.Select(parameter => parameter.Entry)));
            Assert.That(
                refuted.EntryModel.Single().Value.IntegerNumericValue,
                kind == "captured-return"
                    ? Is.EqualTo(new System.Numerics.BigInteger(3))
                    : Is.AnyOf(new System.Numerics.BigInteger(0), new System.Numerics.BigInteger(1))
            );
        }
        if (kind == "assume-region")
        {
            Assert.That(
                total.Program.GetBlock(total.Program.Entry).Instructions.OfType<IrAssignInstruction>().Select(assign => assign.Target),
                Is.EqualTo(
                    total.Parameters.SelectMany(parameter =>
                        (
                            (parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault)
                                ? throw new System.ArgumentException("Value must be initialized.", nameof(parameter))
                                : (ImmutableArray.Create(parameter.Current, parameter.Old))
                        )
                    )
                )
            );
            var point = total.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrAssumeInstruction>().Single();
            Assert.That(proven.BodyAssumptions, Does.Contain(point.Operation));
        }
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        Assert.That(response.Errors, Is.Empty);

        var claims = total
            .Clauses.Where(clause => clause.Kind == SharpProof.CompilerArtifact.CompilerContractKind.Ensures)
            .ToImmutableArray();
        var first = response.ClaimResults.Single(result => result.ClaimId == claims[0].ClaimId);

        Assert.That(first.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        if (kind is "captured-return" or "nested-rethrow")
        {
            var second = response.ClaimResults.Single(result => result.ClaimId == claims[1].ClaimId);
            Assert.That(second.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(second.Model, Is.Not.Empty);
        }
        if (kind == "assume-region")
        {
            Assert.That(first.Assumptions.Single(assumption => assumption.Kind == WorkerAssumptionKind.UserAssume).Used, Is.True);
        }

        Assert.That(first.Vacuity, Is.EqualTo(kind == "all-throw" ? WorkerVacuityKind.NoModeledNormalReturn : WorkerVacuityKind.None));
    }
}
